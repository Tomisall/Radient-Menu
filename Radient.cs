using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using System.Xml;
using Timer = System.Windows.Forms.Timer;

namespace Radient
{
    internal enum Palette { Windows, Apps, Websites, Teams, Folders }

    public sealed class Switcher : ApplicationContext
    {
        private const int HoldMilliseconds = 200;
        private const ushort BacktickScanCode = 0x29;
        private const int Zero = 0x30;
        private const int Tab = 0x09;
        private const int Escape = 0x1B;
        private const int WindowPageSize = 8;
        private const int PinPageSize = 12;

        private readonly RadialMenu menu = new RadialMenu();
        private readonly Timer timer = new Timer { Interval = 16 };
        private readonly NotifyIcon tray;
        private readonly Icon appIcon;
        private readonly ContextMenuStrip trayMenu = new ContextMenuStrip();
        private readonly Native.KeyboardProc keyboardProc;
        private readonly IntPtr hook;
        private static readonly string SettingsDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Radient");
        private readonly string pinsFile = Path.Combine(SettingsDirectory, "pins.txt");
        private readonly string websitesFile = Path.Combine(SettingsDirectory, "websites.txt");
        private readonly string teamsFile = Path.Combine(SettingsDirectory, "teams-webhook.dat");
        private readonly string foldersFile = Path.Combine(SettingsDirectory, "folders.txt");
        private readonly string appearanceFile = Path.Combine(SettingsDirectory, "appearance.txt");
        private Uri teamsEndpoint;
        private List<MenuEntry> teamsEntries = new List<MenuEntry>();
        private Task<List<MenuEntry>> teamsRefresh;
        private DateTime teamsRefreshAfter;
        private bool teamsRefreshFailed;

        private bool held, passingBacktick, paletteKeyUsed, canceled, configuring;
        private int pressedAt, page, shownPage = -1;
        private Palette palette, shownPalette;
        private Point origin;
        private List<MenuEntry> entries = new List<MenuEntry>();
        private readonly HashSet<int> consumedKeys = new HashSet<int>();

        public static void Run(string iconPath)
        {
            bool first;
            using (var instance = new Mutex(true, @"Local\Radient.WindowSwitcher", out first))
            {
                if (!first)
                {
                    MessageBox.Show("Radient is already running. Look for its icon in the notification area.", "Radient");
                    return;
                }

                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                using (var exitSignal = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\Radient.Exit"))
                using (var appIcon = new Icon(iconPath))
                using (var trayIcon = new Icon(appIcon, SystemInformation.SmallIconSize))
                using (var switcher = new Switcher(appIcon, trayIcon))
                using (var exitTimer = new Timer { Interval = 200 })
                {
                    exitTimer.Tick += (sender, args) =>
                    {
                        if (exitSignal.WaitOne(0))
                            switcher.ExitThread();
                    };
                    exitTimer.Start();
                    Application.Run(switcher);
                }
            }
        }

        private Switcher(Icon appIcon, Icon trayIcon)
        {
            this.appIcon = appIcon;
            menu.Icon = appIcon;
            keyboardProc = OnKeyboard;
            hook = Native.SetWindowsHookEx(13, keyboardProc, Native.GetModuleHandle(null), 0);
            if (hook == IntPtr.Zero)
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not install the Radient hotkey.");

            var handle = menu.Handle;
            timer.Tick += UpdateMenu;
            trayMenu.Items.Add("Configure pinned apps...", null, (sender, args) => ConfigurePins(Palette.Apps));
            trayMenu.Items.Add("Configure websites...", null, (sender, args) => ConfigurePins(Palette.Websites));
            trayMenu.Items.Add("Configure Teams webhook...", null, (sender, args) => ConfigureTeams());
            trayMenu.Items.Add("Configure folders...", null, (sender, args) => ConfigurePins(Palette.Folders));
            trayMenu.Items.Add("Appearance...", null, (sender, args) => ConfigureAppearance());
            trayMenu.Items.Add("Exit", null, (sender, args) => ExitThread());
            tray = new NotifyIcon
            {
                Icon = trayIcon,
                Text = "Radient - hold backtick to switch windows",
                ContextMenuStrip = trayMenu,
                Visible = true
            };
            menu.IconLoadFailed += Notify;
            LoadAppearance();
            teamsEndpoint = LoadTeamsEndpoint();
            menu.BeginInvoke((Action)RefreshTeams);
        }

        private IntPtr OnKeyboard(int code, IntPtr message, IntPtr data)
        {
            if (code < 0)
                return Native.CallNextHookEx(hook, code, message, data);

            int flags = Marshal.ReadInt32(data, 8);
            if ((flags & 0x10) != 0)
                return Native.CallNextHookEx(hook, code, message, data);

            int vk = Marshal.ReadInt32(data);
            // UK and US layouts assign different virtual keys to the same physical key.
            bool backtick = (flags & 0x01) == 0 && Marshal.ReadInt32(data, 4) == BacktickScanCode;
            int kind = message.ToInt32();
            bool down = kind == 0x100 || kind == 0x104;
            bool up = kind == 0x101 || kind == 0x105;
            if (up && consumedKeys.Remove(vk))
                return new IntPtr(1);
            if (down && consumedKeys.Contains(vk))
                return new IntPtr(1);

            if (backtick && !held)
            {
                if (down && (configuring || Native.ModifierPressed()))
                    passingBacktick = true;
                if (passingBacktick)
                {
                    if (up)
                        passingBacktick = false;
                    return Native.CallNextHookEx(hook, code, message, data);
                }
            }

            if (backtick && held && up)
            {
                held = false;
                timer.Stop();
                bool tap = !canceled && !paletteKeyUsed && !menu.Visible &&
                    unchecked(Environment.TickCount - pressedAt) < HoldMilliseconds;
                MenuEntry choice = !canceled && menu.Visible && shownPalette == palette && shownPage == page
                    ? menu.HitTest(Cursor.Position) : null;
                menu.Hide();
                if (tap && !Native.TypeScanCode(BacktickScanCode))
                    menu.BeginInvoke((Action)(() => Notify("Could not type the backtick in the active app.")));
                if (choice != null)
                    menu.BeginInvoke((Action)(() => Activate(choice)));
                return new IntPtr(1);
            }

            if (backtick && down)
            {
                if (!held)
                {
                    held = true;
                    paletteKeyUsed = canceled = false;
                    palette = Palette.Windows;
                    page = 0;
                    shownPage = -1;
                    pressedAt = Environment.TickCount;
                    origin = Cursor.Position;
                    timer.Start();
                }
                return new IntPtr(1);
            }

            if (held && !canceled && down)
            {
                bool paletteKey = vk >= Zero && vk <= Zero + (int)Palette.Folders;
                if (paletteKey || vk == Escape || (vk == Tab && menu.Visible && shownPalette == palette))
                {
                    consumedKeys.Add(vk);
                    if (paletteKey)
                    {
                        paletteKeyUsed = true;
                        var next = (Palette)(vk - Zero);
                        if (next != palette)
                        {
                            palette = next;
                            page = 0;
                        }
                    }
                    else if (vk == Tab)
                        page = (page + 1) % PageCount(entries.Count, palette);
                    else if (vk == Escape)
                    {
                        canceled = true;
                        menu.Hide();
                        timer.Stop();
                    }
                    return new IntPtr(1);
                }
            }

            return Native.CallNextHookEx(hook, code, message, data);
        }

        private static int PageSize(Palette kind)
        {
            return kind == Palette.Windows ? WindowPageSize : PinPageSize;
        }

        private static int PageCount(int count, Palette kind)
        {
            return Math.Max(1, (count + PageSize(kind) - 1) / PageSize(kind));
        }

        private void UpdateMenu(object sender, EventArgs args)
        {
            if (!paletteKeyUsed && unchecked(Environment.TickCount - pressedAt) < HoldMilliseconds)
                return;

            if (shownPage == -1 || shownPalette != palette)
            {
                if (palette == Palette.Windows)
                    entries = Native.OpenWindows();
                else if (palette == Palette.Teams)
                {
                    RefreshTeams();
                    entries = teamsEntries;
                }
                else
                {
                    List<Pin> pins;
                    if (!TryReadPins(palette, out pins))
                    {
                        canceled = true;
                        timer.Stop();
                        menu.Hide();
                        return;
                    }
                    entries = pins.ConvertAll(pin => new MenuEntry(pin.Label, IntPtr.Zero, pin));
                }
            }

            int pages = PageCount(entries.Count, palette);
            page %= pages;
            if (!menu.Visible || shownPalette != palette || shownPage != page)
            {
                int size = PageSize(palette);
                int start = page * size;
                var items = entries.GetRange(start, Math.Min(size, entries.Count - start));
                string teamsHint = palette != Palette.Teams ? null :
                    teamsEndpoint == null ? "Configure via tray" :
                    teamsRefresh != null ? "Loading - reopen shortly" :
                    teamsRefreshFailed ? "Refresh failed" : "No recent chats";
                menu.Display(origin, items, palette, page, pages, teamsHint);
                shownPalette = palette;
                shownPage = page;
            }
            menu.UpdateHover();
        }

        private void Activate(MenuEntry entry)
        {
            if (entry.TeamsChat != null)
            {
                var desktop = new UriBuilder(entry.TeamsChat) { Scheme = "msteams", Port = -1 }.Uri;
                try
                {
                    Process.Start(new ProcessStartInfo(desktop.AbsoluteUri) { UseShellExecute = true });
                }
                catch (Win32Exception)
                {
                    try
                    {
                        Process.Start(new ProcessStartInfo(entry.TeamsChat.AbsoluteUri) { UseShellExecute = true });
                    }
                    catch (Win32Exception error)
                    {
                        Notify("Could not open \"" + entry.Label + "\": " + error.Message);
                    }
                }
                return;
            }
            if (entry.Pin == null)
            {
                if (!Native.ActivateWindow(entry.Window))
                    Notify("Windows did not let Radient switch to \"" + entry.Label + "\".");
                return;
            }
            if (entry.Pin.Kind == Palette.Folders && !entry.Pin.FolderExists())
            {
                Notify("Could not open \"" + entry.Label + "\": the folder is missing or inaccessible.");
                return;
            }
            try
            {
                Process.Start(entry.Pin.StartInfo());
            }
            catch (Win32Exception error)
            {
                Notify("Could not open \"" + entry.Label + "\": " + error.Message);
            }
        }

        private string PinFile(Palette kind)
        {
            switch (kind)
            {
                case Palette.Apps: return pinsFile;
                case Palette.Websites: return websitesFile;
                case Palette.Folders: return foldersFile;
                default: throw new ArgumentOutOfRangeException("kind");
            }
        }

        private bool TryReadPins(Palette kind, out List<Pin> pins)
        {
            pins = new List<Pin>();
            try
            {
                foreach (string line in File.ReadAllLines(PinFile(kind)))
                {
                    if (string.IsNullOrWhiteSpace(line))
                        continue;
                    string[] fields = line.Split(new[] { '\t' }, 3);
                    pins.Add(new Pin(kind, fields[0], fields.Length > 1 ? fields[1] : "",
                        fields.Length > 2 ? fields[2] : ""));
                }
                return true;
            }
            catch (FileNotFoundException) { return true; }
            catch (DirectoryNotFoundException) { return true; }
            catch (IOException error) { NotifyPinReadError(kind, error); }
            catch (UnauthorizedAccessException error) { NotifyPinReadError(kind, error); }
            catch (ArgumentException error) { NotifyPinReadError(kind, error); }
            catch (NotSupportedException error) { NotifyPinReadError(kind, error); }
            return false;
        }

        private void NotifyPinReadError(Palette kind, Exception error)
        {
            Notify("Could not read " + Pin.PaletteTitle(kind).ToLowerInvariant() + ": " + error.Message);
        }

        private void ConfigurePins(Palette kind)
        {
            Configure(() =>
            {
                List<Pin> pins;
                if (TryReadPins(kind, out pins))
                    using (var dialog = new PinsDialog(kind, pins, updated => SavePins(kind, updated)))
                        ShowConfigurationDialog(dialog);
            });
        }

        private void Configure(Action showDialog)
        {
            if (held)
            {
                canceled = true;
                timer.Stop();
                menu.Hide();
            }
            configuring = true;
            try { showDialog(); }
            finally { configuring = false; }
        }

        private void ShowConfigurationDialog(Form dialog)
        {
            dialog.Icon = appIcon;
            dialog.ShowDialog();
        }

        private void LoadAppearance()
        {
            try
            {
                string[] settings = File.ReadAllLines(appearanceFile);
                if (settings.Length < 1 || settings.Length > 2)
                    throw new FormatException("Invalid appearance settings.");
                var theme = PaletteTheme.Parse(settings[0]);
                using (Font font = settings.Length == 2 ? PaletteAppearanceDialog.ParseFont(settings[1]) : null)
                    menu.ApplyAppearance(theme, font);
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
            catch (IOException) { NotifyAppearanceReadError(); }
            catch (UnauthorizedAccessException) { NotifyAppearanceReadError(); }
            catch (FormatException) { NotifyAppearanceReadError(); }
            catch (ArgumentException) { NotifyAppearanceReadError(); }
            catch (NotSupportedException) { NotifyAppearanceReadError(); }
        }

        private void NotifyAppearanceReadError()
        {
            Notify("Could not read the palette appearance settings. Using the default appearance.");
        }

        private void ConfigureAppearance()
        {
            Configure(() =>
            {
                using (var dialog = new PaletteAppearanceDialog(menu.Theme, menu.PaletteFont, (theme, font) =>
                {
                    Directory.CreateDirectory(SettingsDirectory);
                    var settings = font == null ? new[] { theme.Name } :
                        new[] { theme.Name, new FontConverter().ConvertToInvariantString(font) };
                    File.WriteAllLines(appearanceFile, settings);
                    menu.ApplyAppearance(theme, font);
                }))
                    ShowConfigurationDialog(dialog);
            });
        }

        private Uri LoadTeamsEndpoint()
        {
            try { return TeamsChats.ReadEndpoint(teamsFile); }
            catch (FileNotFoundException) { return null; }
            catch (DirectoryNotFoundException) { return null; }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            catch (CryptographicException) { }
            catch (ArgumentException) { }
            Notify("Could not read the Teams webhook. Save the URL again via the tray menu.");
            return null;
        }

        private void ConfigureTeams()
        {
            Configure(() =>
            {
                using (var dialog = new TeamsWebhookDialog(teamsEndpoint, SaveTeamsEndpoint))
                    ShowConfigurationDialog(dialog);
            });
        }

        private void SaveTeamsEndpoint(Uri endpoint)
        {
            TeamsChats.WriteEndpoint(teamsFile, endpoint);
            if (Equals(teamsEndpoint, endpoint))
                return;
            teamsEndpoint = endpoint;
            teamsEntries = new List<MenuEntry>();
            teamsRefresh = null;
            teamsRefreshAfter = DateTime.MinValue;
            teamsRefreshFailed = false;
            RefreshTeams();
        }

        private async void RefreshTeams()
        {
            if (teamsEndpoint == null || teamsRefresh != null || DateTime.UtcNow < teamsRefreshAfter)
                return;

            var request = TeamsChats.FetchAsync(teamsEndpoint);
            teamsRefresh = request;
            string error = null;
            try
            {
                var chats = await request;
                if (teamsRefresh == request)
                    teamsEntries = chats;
            }
            catch (InvalidDataException failure) { error = failure.Message; }
            catch (HttpRequestException) { error = "Could not get a response from the Teams webhook."; }
            catch (TaskCanceledException) { error = "The Teams webhook timed out."; }

            if (teamsRefresh != request)
                return;
            teamsRefresh = null;
            teamsRefreshFailed = error != null;
            teamsRefreshAfter = DateTime.UtcNow.AddMinutes(teamsRefreshFailed ? 1 : 5);
            if (teamsRefreshFailed)
                Notify(error);
        }

        private void SavePins(Palette kind, Pin[] pins)
        {
            string file = PinFile(kind);
            Directory.CreateDirectory(Path.GetDirectoryName(file));
            File.WriteAllLines(file, Array.ConvertAll(pins, pin =>
                pin.IconPath.Length > 0 ? pin.Target + "\t" + pin.Name + "\t" + pin.IconPath :
                pin.Name.Length > 0 ? pin.Target + "\t" + pin.Name : pin.Target));
        }

        private void Notify(string message)
        {
            tray.ShowBalloonTip(3500, "Radient", message, ToolTipIcon.Warning);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                teamsRefresh = null;
                Native.UnhookWindowsHookEx(hook);
                timer.Dispose();
                tray.Dispose();
                trayMenu.Dispose();
                menu.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    internal sealed class MenuEntry
    {
        public readonly string Label;
        public readonly Pin Pin;
        public readonly IntPtr Window;
        public readonly Uri TeamsChat;
        public readonly string TeamsPhoto;

        public MenuEntry(string label, IntPtr window, Pin pin = null, Uri teamsChat = null, string teamsPhoto = null)
        {
            Label = label;
            Window = window;
            Pin = pin;
            TeamsChat = teamsChat;
            TeamsPhoto = teamsPhoto;
        }
    }

    internal static class TeamsChats
    {
        private const int MaxResponseBytes = 2 * 1024 * 1024;
        private static readonly HttpClient Client = new HttpClient(new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false
        })
        {
            Timeout = TimeSpan.FromSeconds(30),
            MaxResponseContentBufferSize = MaxResponseBytes
        };

        private static bool TryHttpsUrl(string text, out Uri url)
        {
            return Uri.TryCreate(text.Trim(), UriKind.Absolute, out url) &&
                url.Scheme == Uri.UriSchemeHttps && url.IsDefaultPort && url.UserInfo.Length == 0 &&
                url.IsWellFormedOriginalString();
        }

        public static Uri ParseEndpoint(string text)
        {
            Uri url;
            if (!TryHttpsUrl(text, out url) || url.Fragment.Length != 0 ||
                (!url.Host.EndsWith(".api.powerplatform.com", StringComparison.OrdinalIgnoreCase) &&
                 !url.Host.EndsWith(".logic.azure.com", StringComparison.OrdinalIgnoreCase)))
                throw new ArgumentException("Enter the HTTPS webhook URL copied from Power Automate.");
            return url;
        }

        public static Uri ReadEndpoint(string path)
        {
            byte[] plaintext = ProtectedData.Unprotect(File.ReadAllBytes(path), null, DataProtectionScope.CurrentUser);
            return ParseEndpoint(Encoding.UTF8.GetString(plaintext));
        }

        public static void WriteEndpoint(string path, Uri endpoint)
        {
            if (endpoint == null)
            {
                try { File.Delete(path); }
                catch (DirectoryNotFoundException) { }
            }
            else
            {
                byte[] plaintext = Encoding.UTF8.GetBytes(endpoint.AbsoluteUri);
                byte[] ciphertext = ProtectedData.Protect(plaintext, null, DataProtectionScope.CurrentUser);
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                File.WriteAllBytes(path, ciphertext);
            }
        }

        public static Task<List<MenuEntry>> FetchAsync(Uri endpoint)
        {
            return FetchAsync(Client, endpoint);
        }

        internal static async Task<List<MenuEntry>> FetchAsync(HttpClient client, Uri endpoint)
        {
            using (var content = new StringContent("{\"type\":\"message\",\"attachments\":[]}",
                Encoding.UTF8, "application/json"))
            using (var response = await client.PostAsync(endpoint, content).ConfigureAwait(false))
            {
                if (response.StatusCode == HttpStatusCode.Accepted)
                    throw new InvalidDataException("The Teams webhook returned 202. Set the Response action to return 200 and the List chats body.");
                if (response.StatusCode != HttpStatusCode.OK)
                    throw new InvalidDataException("The Teams webhook returned HTTP " + (int)response.StatusCode + ".");
                if (response.Content == null)
                    throw new InvalidDataException("The Teams webhook returned an empty response.");
                return ParseResponse(await response.Content.ReadAsStringAsync().ConfigureAwait(false));
            }
        }

        internal static List<MenuEntry> ParseResponse(string json)
        {
            var parser = new JavaScriptSerializer { MaxJsonLength = MaxResponseBytes, RecursionLimit = 16 };
            IDictionary<string, object> root;
            try { root = parser.DeserializeObject(json) as IDictionary<string, object>; }
            catch (ArgumentException) { throw new InvalidDataException("The Teams webhook did not return valid JSON."); }
            catch (InvalidOperationException) { throw new InvalidDataException("The Teams webhook did not return valid JSON."); }
            object chats;
            var rows = root != null && root.TryGetValue("value", out chats) ? chats as object[] : null;
            if (rows == null)
                throw new InvalidDataException("The Teams webhook must return the List chats body with a value array.");

            var entries = new List<MenuEntry>();
            for (int i = 0; i < Math.Min(rows.Length, 12); i++)
            {
                var row = rows[i] as IDictionary<string, object>;
                object id, topic, photo;
                if (row == null || !row.TryGetValue("id", out id) || string.IsNullOrWhiteSpace(id as string))
                    throw new InvalidDataException("A chat in the Teams webhook response is missing its conversation ID.");
                string label = row.TryGetValue("topic", out topic) ? topic as string : null;
                if (string.IsNullOrWhiteSpace(label))
                    label = "Unnamed chat " + (i + 1);
                var url = new Uri("https://teams.microsoft.com/l/chat/" + Uri.EscapeDataString(((string)id).Trim()) +
                    "/conversations");
                string avatar = row.TryGetValue("photo", out photo) && photo != null ? photo as string ?? "" : null;
                entries.Add(new MenuEntry(label.Trim(), IntPtr.Zero, teamsChat: url, teamsPhoto: avatar));
            }
            return entries;
        }
    }

    internal sealed class TeamsWebhookDialog : Form
    {
        public TeamsWebhookDialog(Uri endpoint, Action<Uri> save)
        {
            Text = "Configure Teams webhook";
            ClientSize = new Size(520, 135);
            StartPosition = FormStartPosition.CenterScreen;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            ShowInTaskbar = MaximizeBox = MinimizeBox = false;

            var label = new Label
            {
                Text = "Paste the Power Automate webhook URL. Leave blank and save to disable.\n" +
                    "The URL is private: only use an endpoint approved for your chat data.",
                Bounds = new Rectangle(12, 12, 496, 40)
            };
            var url = new TextBox
            {
                Bounds = new Rectangle(12, 55, 496, 24),
                UseSystemPasswordChar = true,
                Text = endpoint == null ? "" : endpoint.AbsoluteUri
            };
            var ok = new Button { Text = "Save", Bounds = new Rectangle(350, 96, 75, 26) };
            var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, Bounds = new Rectangle(433, 96, 75, 26) };
            ok.Click += (sender, args) =>
            {
                try
                {
                    save(string.IsNullOrWhiteSpace(url.Text) ? null : TeamsChats.ParseEndpoint(url.Text));
                    DialogResult = DialogResult.OK;
                }
                catch (ArgumentException error) { ShowError(error.Message); }
                catch (IOException) { ShowError("Could not write the Teams webhook settings."); }
                catch (UnauthorizedAccessException) { ShowError("Could not write the Teams webhook settings."); }
                catch (CryptographicException) { ShowError("Windows could not protect the Teams webhook URL."); }
            };
            Controls.AddRange(new Control[] { label, url, ok, cancel });
            AcceptButton = ok;
            CancelButton = cancel;
        }

        private void ShowError(string message)
        {
            MessageBox.Show(this, message, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    internal sealed class Pin
    {
        private const string ShellFolderPrefix = "shell:::";
        private static readonly string AliasDirectory = System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WindowsApps") + "\\";
        private readonly bool isShellFolder;
        private readonly string shellFolderLabel;
        public readonly Palette Kind;
        public readonly string Target;
        public readonly string Name;
        public readonly string IconPath;
        public readonly Uri Website;

        public Pin(Palette kind, string target, string name = "", string iconPath = "")
        {
            Kind = kind;
            if (name.IndexOfAny(new[] { '\t', '\r', '\n' }) >= 0)
                throw new ArgumentException("Enter a display name on one line without tabs.");
            Name = name.Trim();
            IconPath = iconPath.Length == 0 ? "" : Path.GetFullPath(iconPath);
            if (kind == Palette.Websites)
            {
                if (!Uri.TryCreate(target.Trim(), UriKind.Absolute, out Website) ||
                    (Website.Scheme != Uri.UriSchemeHttps && Website.Scheme != Uri.UriSchemeHttp) ||
                    Website.Host.Length == 0 || !Website.IsWellFormedOriginalString())
                    throw new ArgumentException("Enter a full website URL starting with https:// or http://.");
                Target = Website.AbsoluteUri;
            }
            else if (kind == Palette.Folders)
            {
                Target = FolderPath(target);
                isShellFolder = Target.StartsWith(ShellFolderPrefix, StringComparison.Ordinal);
                if (isShellFolder)
                    shellFolderLabel = Native.GetShellFolderLabel(Target);
            }
            else
                Target = AppPath(target);
        }

        public static string PaletteTitle(Palette kind)
        {
            switch (kind)
            {
                case Palette.Apps: return "Pinned apps";
                case Palette.Websites: return "Websites";
                case Palette.Folders: return "Folders";
                default: throw new ArgumentOutOfRangeException("kind");
            }
        }

        private static string AppPath(string path)
        {
            path = Environment.ExpandEnvironmentVariables(path.Trim().Trim('"', '\''));
            string root = Path.GetPathRoot(path);
            string extension = Path.GetExtension(path);
            if (string.IsNullOrEmpty(root) || root.Length < 3 ||
                (!extension.Equals(".exe", StringComparison.OrdinalIgnoreCase) &&
                 !extension.Equals(".lnk", StringComparison.OrdinalIgnoreCase)))
                throw new ArgumentException("Enter a full path to an .exe or .lnk file.");
            return Path.GetFullPath(path);
        }

        private static string FolderPath(string path)
        {
            path = path.Trim();
            if (path.Length >= 2 && (path[0] == '"' || path[0] == '\'') && path[0] == path[path.Length - 1])
                path = path.Substring(1, path.Length - 2);
            if (path.StartsWith(ShellFolderPrefix, StringComparison.OrdinalIgnoreCase))
            {
                Guid id;
                if (!Guid.TryParseExact(path.Substring(ShellFolderPrefix.Length), "B", out id))
                    throw new ArgumentException("Enter a shell folder location in the form shell:::{GUID}.");
                return ShellFolderPrefix + id.ToString("B");
            }
            path = Environment.ExpandEnvironmentVariables(path);
            string root = Path.GetPathRoot(path);
            if (string.IsNullOrEmpty(root) || root.Length < 3)
                throw new ArgumentException("Enter a full folder path or a shell:::{GUID} location.");
            path = Path.GetFullPath(path);
            return path == Path.GetPathRoot(path) ? path : path.TrimEnd(Path.DirectorySeparatorChar);
        }

        public bool FolderExists()
        {
            return isShellFolder ? shellFolderLabel != null : Directory.Exists(Target);
        }

        public string Label
        {
            get
            {
                if (Name.Length > 0)
                    return Name;
                if (Website != null)
                    return Website.Host;
                if (Kind == Palette.Folders)
                {
                    if (isShellFolder)
                        return shellFolderLabel ?? Target;
                    string folder = Path.GetFileName(Target);
                    return folder.Length == 0 ? Target : folder;
                }
                return Path.GetFileNameWithoutExtension(Target);
            }
        }

        public override string ToString()
        {
            return Label + "  -  " + Target +
                (IconPath.Length == 0 ? "" : "  (icon: " + Path.GetFileName(IconPath) + ")");
        }

        public ProcessStartInfo StartInfo()
        {
            if (isShellFolder)
            {
                string explorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
                return new ProcessStartInfo(explorer, Target) { UseShellExecute = false };
            }
            if (Kind == Palette.Folders)
                return new ProcessStartInfo(Target) { UseShellExecute = true, Verb = "explore" };
            // App execution aliases can be passed directly to CreateProcess without resolving the reparse point.
            bool alias = Website == null && Target.StartsWith(AliasDirectory, StringComparison.OrdinalIgnoreCase) &&
                Target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);
            return new ProcessStartInfo(Target) { UseShellExecute = !alias };
        }
    }

    internal static class PinnedIcon
    {
        public const int Size = 32;

        static PinnedIcon()
        {
            Svg.SvgDocument.ResolveExternalXmlEntites = Svg.ExternalType.None;
            Svg.SvgDocument.ResolveExternalImages = Svg.ExternalType.None;
            Svg.SvgDocument.ResolveExternalElements = Svg.ExternalType.None;
        }

        public static bool TryLoad(string path, out Bitmap bitmap, out string error)
        {
            bitmap = null;
            error = null;
            try
            {
                string extension = Path.GetExtension(path);
                using (var stream = File.OpenRead(path))
                {
                    if (extension.Equals(".ico", StringComparison.OrdinalIgnoreCase))
                    {
                        using (var icon = new Icon(stream, Size, Size))
                            bitmap = icon.ToBitmap();
                    }
                    else if (extension.Equals(".svg", StringComparison.OrdinalIgnoreCase))
                    {
                        bitmap = LoadSvg(stream);
                        if (bitmap == null)
                        {
                            error = "The file does not contain a renderable SVG image.";
                            return false;
                        }
                    }
                    else
                    {
                        bitmap = LoadRaster(stream, false);
                        if (bitmap == null)
                        {
                            error = "Choose an SVG, PNG, JPEG, or ICO file.";
                            return false;
                        }
                    }
                }
                return true;
            }
            catch (IOException ex) { error = ex.Message; }
            catch (UnauthorizedAccessException ex) { error = ex.Message; }
            catch (XmlException ex) { error = "Could not read the SVG: " + ex.Message; }
            catch (Svg.Exceptions.SvgMemoryException ex) { error = ex.Message; }
            catch (ArgumentException) { error = "The file is not a readable SVG, PNG, JPEG, or ICO image."; }
            // GDI+ can report invalid image data as OutOfMemoryException.
            catch (OutOfMemoryException) { error = "The image could not be decoded."; }
            return false;
        }

        private static Bitmap LoadSvg(Stream stream)
        {
            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Ignore,
                XmlResolver = null,
                MaxCharactersInDocument = 1024 * 1024
            };
            using (var reader = XmlReader.Create(stream, settings))
            {
                if (reader.MoveToContent() != XmlNodeType.Element || reader.LocalName != "svg" ||
                    reader.NamespaceURI != "http://www.w3.org/2000/svg")
                    return null;

                using (var subtree = reader.ReadSubtree())
                {
                    var document = Svg.SvgDocument.Open<Svg.SvgDocument>(subtree);
                    if (document == null)
                        return null;
                    SizeF size = document.GetDimensions();
                    if (!(size.Width > 0) || !(size.Height > 0) ||
                        float.IsInfinity(size.Width) || float.IsInfinity(size.Height))
                        return null;
                    double scale = Size / (double)Math.Max(size.Width, size.Height);
                    using (var image = document.Draw(Math.Max(1, (int)Math.Round(size.Width * scale)),
                        Math.Max(1, (int)Math.Round(size.Height * scale))))
                        return image == null ? null : Resize(image);
                }
            }
        }

        private static Bitmap LoadRaster(Stream stream, bool smallImageOnly)
        {
            using (var image = Image.FromStream(stream, false, !smallImageOnly))
            {
                Guid format = image.RawFormat.Guid;
                if ((format != System.Drawing.Imaging.ImageFormat.Png.Guid &&
                     format != System.Drawing.Imaging.ImageFormat.Jpeg.Guid) ||
                    (smallImageOnly && (image.Width > 1024 || image.Height > 1024)))
                    return null;
                return Resize(image);
            }
        }

        public static Bitmap LoadFavicon(byte[] bytes)
        {
            try
            {
                using (var stream = new MemoryStream(bytes, false))
                {
                    if (bytes.Length >= 4 && bytes[0] == 0 && bytes[1] == 0 && bytes[2] == 1 && bytes[3] == 0)
                    {
                        using (var icon = new Icon(stream, Size, Size))
                            return icon.ToBitmap();
                    }
                    return LoadRaster(stream, true);
                }
            }
            catch (ArgumentException) { return null; }
            catch (OutOfMemoryException) { return null; }
            catch (ExternalException) { return null; }
        }

        public static Bitmap LoadTeamsPhoto(string base64)
        {
            const int maxPhotoBytes = 96 * 1024;
            if (base64.Length == 0 || base64.Length > maxPhotoBytes * 4 / 3)
                return null;
            try
            {
                byte[] bytes = Convert.FromBase64String(base64);
                bool jpeg = bytes.Length >= 3 && bytes[0] == 0xff && bytes[1] == 0xd8 && bytes[2] == 0xff;
                bool png = bytes.Length >= 8 && bytes[0] == 137 && bytes[1] == 80 && bytes[2] == 78 && bytes[3] == 71 &&
                    bytes[4] == 13 && bytes[5] == 10 && bytes[6] == 26 && bytes[7] == 10;
                if (!jpeg && !png)
                    return null;
                using (var stream = new MemoryStream(bytes, false))
                    return LoadRaster(stream, true);
            }
            catch (FormatException) { return null; }
            catch (ArgumentException) { return null; }
            catch (OutOfMemoryException) { return null; }
            catch (ExternalException) { return null; }
        }

        private static Bitmap Resize(Image image)
        {
            double scale = Math.Min((double)Size / image.Width, (double)Size / image.Height);
            int width = Math.Max(1, (int)Math.Round(image.Width * scale));
            int height = Math.Max(1, (int)Math.Round(image.Height * scale));
            var bitmap = new Bitmap(Size, Size);
            using (var graphics = Graphics.FromImage(bitmap))
            {
                graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
                graphics.DrawImage(image, (Size - width) / 2, (Size - height) / 2, width, height);
            }
            return bitmap;
        }
    }

    internal sealed class WebsiteFavicons
    {
        private const int MaxBytes = 256 * 1024;
        private const int TimeoutMilliseconds = 3500;
        private readonly Dictionary<Uri, Task<byte[]>> requests = new Dictionary<Uri, Task<byte[]>>();
        private readonly SemaphoreSlim slots = new SemaphoreSlim(4);

        public Task<byte[]> Get(Uri website)
        {
            var url = new UriBuilder(website.Scheme, website.IdnHost, website.Port, "/favicon.ico").Uri;
            Task<byte[]> request;
            if (!requests.TryGetValue(url, out request))
            {
                request = DownloadAsync(url);
                requests.Add(url, request);
            }
            return request;
        }

        private async Task<byte[]> DownloadAsync(Uri url)
        {
            await slots.WaitAsync().ConfigureAwait(false);
            try { return await Task.Run(() => Download(url)).ConfigureAwait(false); }
            finally { slots.Release(); }
        }

        private static byte[] Download(Uri url)
        {
            var request = (HttpWebRequest)WebRequest.Create(url);
            request.AllowAutoRedirect = false;
            request.UseDefaultCredentials = false;
            request.Timeout = TimeoutMilliseconds;
            request.ReadWriteTimeout = TimeoutMilliseconds;
            request.Accept = "image/x-icon,image/vnd.microsoft.icon,image/png,image/jpeg";
            try
            {
                var elapsed = Stopwatch.StartNew();
                using (var response = (HttpWebResponse)request.GetResponse())
                {
                    if (response.StatusCode != HttpStatusCode.OK || response.ContentLength > MaxBytes)
                        return null;
                    using (var source = response.GetResponseStream())
                    using (var target = new MemoryStream())
                    {
                        var buffer = new byte[4096];
                        int count;
                        while ((count = source.Read(buffer, 0, buffer.Length)) > 0)
                        {
                            if (target.Length + count > MaxBytes || elapsed.ElapsedMilliseconds > TimeoutMilliseconds)
                                return null;
                            target.Write(buffer, 0, count);
                        }
                        return target.ToArray();
                    }
                }
            }
            catch (WebException error)
            {
                if (error.Response != null)
                    error.Response.Dispose();
                return null;
            }
            catch (IOException) { return null; }
        }
    }

    internal sealed class PaletteTheme
    {
        public static readonly PaletteTheme[] Options =
        {
            new PaletteTheme("Original", Color.FromArgb(30, 35, 51), Color.FromArgb(33, 96, 169),
                Color.FromArgb(102, 122, 160), Color.White, Color.FromArgb(182, 198, 227), Color.FromArgb(18, 22, 32)),
            new PaletteTheme("Light", Color.FromArgb(246, 248, 252), Color.FromArgb(203, 223, 248),
                Color.FromArgb(121, 141, 171), Color.FromArgb(24, 35, 54), Color.FromArgb(60, 78, 105),
                Color.FromArgb(226, 232, 242)),
            new PaletteTheme("Midnight", Color.FromArgb(31, 23, 50), Color.FromArgb(88, 50, 133),
                Color.FromArgb(150, 113, 187), Color.White, Color.FromArgb(221, 202, 245), Color.FromArgb(23, 17, 40)),
            new PaletteTheme("High contrast", Color.Black, Color.FromArgb(0, 61, 126),
                Color.White, Color.White, Color.White, Color.Black)
        };

        public readonly string Name;
        public readonly Color Tile, Selected, Outline, Text, Hint, Preview;

        private PaletteTheme(string name, Color tile, Color selected, Color outline, Color text, Color hint, Color preview)
        {
            Name = name;
            Tile = tile;
            Selected = selected;
            Outline = outline;
            Text = text;
            Hint = hint;
            Preview = preview;
        }

        public static PaletteTheme Parse(string name)
        {
            foreach (var theme in Options)
                if (theme.Name == name)
                    return theme;
            throw new FormatException("Unknown palette theme.");
        }

        public override string ToString() { return Name; }
    }

    internal sealed class PaletteAppearanceDialog : Form
    {
        private const int MinFontSize = 8, MaxFontSize = 11;
        private readonly ComboBox themes = new ComboBox
        {
            DropDownStyle = ComboBoxStyle.DropDownList,
            Bounds = new Rectangle(108, 12, 300, 24)
        };
        private readonly Label normal = new Label
        {
            Text = "Chat or app name", TextAlign = ContentAlignment.MiddleCenter,
            AutoEllipsis = true, Bounds = new Rectangle(12, 86, 192, 36)
        };
        private readonly Label selected = new Label
        {
            Text = "Selected tile", TextAlign = ContentAlignment.MiddleCenter,
            AutoEllipsis = true, Bounds = new Rectangle(216, 86, 192, 36)
        };
        private readonly Label fontName = new Label
        {
            AutoEllipsis = true, Bounds = new Rectangle(216, 49, 192, 24)
        };
        private Font paletteFont;

        public PaletteAppearanceDialog(PaletteTheme theme, Font font, Action<PaletteTheme, Font> save)
        {
            Text = "Palette appearance";
            ClientSize = new Size(420, 179);
            StartPosition = FormStartPosition.CenterScreen;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            ShowInTaskbar = MaximizeBox = MinimizeBox = false;
            paletteFont = font == null ? null : (Font)font.Clone();
            themes.Items.AddRange(PaletteTheme.Options);
            themes.SelectedItem = theme;
            themes.SelectedIndexChanged += (sender, args) => UpdatePreview();

            var chooseFont = new Button { Text = "Choose font...", Bounds = new Rectangle(108, 44, 100, 27) };
            chooseFont.Click += (sender, args) =>
            {
                using (var dialog = new FontDialog
                {
                    Font = paletteFont ?? Font, MinSize = MinFontSize, MaxSize = MaxFontSize,
                    ShowEffects = false, FontMustExist = true, AllowVerticalFonts = false
                })
                    if (dialog.ShowDialog(this) == DialogResult.OK)
                        SetFont(dialog.Font);
            };
            var reset = new Button { Text = "Reset defaults", Bounds = new Rectangle(12, 138, 108, 28) };
            reset.Click += (sender, args) =>
            {
                themes.SelectedIndex = 0;
                SetFont(null);
            };
            var ok = new Button { Text = "Save", Bounds = new Rectangle(246, 138, 75, 28) };
            ok.Click += (sender, args) =>
            {
                try
                {
                    save((PaletteTheme)themes.SelectedItem, paletteFont);
                    DialogResult = DialogResult.OK;
                }
                catch (IOException error) { ShowSaveError(error); }
                catch (UnauthorizedAccessException error) { ShowSaveError(error); }
            };
            var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, Bounds = new Rectangle(333, 138, 75, 28) };
            Controls.AddRange(new Control[]
            {
                new Label { Text = "Colour theme:", Bounds = new Rectangle(12, 15, 92, 24) },
                themes, new Label { Text = "Palette text:", Bounds = new Rectangle(12, 49, 92, 24) },
                chooseFont, fontName, normal, selected, reset, ok, cancel
            });
            AcceptButton = ok;
            CancelButton = cancel;
            UpdatePreview();
        }

        public static Font ParseFont(string value)
        {
            var font = (Font)new FontConverter().ConvertFromInvariantString(value);
            if (font != null && font.SizeInPoints >= MinFontSize && font.SizeInPoints <= MaxFontSize)
                return font;
            if (font != null)
                font.Dispose();
            throw new FormatException("Invalid palette font size.");
        }

        private void SetFont(Font font)
        {
            Font previous = paletteFont;
            paletteFont = font == null ? null : (Font)font.Clone();
            UpdatePreview();
            if (previous != null)
                previous.Dispose();
        }

        private void UpdatePreview()
        {
            var theme = (PaletteTheme)themes.SelectedItem;
            normal.BackColor = theme.Tile;
            selected.BackColor = theme.Selected;
            normal.ForeColor = selected.ForeColor = theme.Text;
            normal.Font = selected.Font = paletteFont ?? Font;
            fontName.Text = paletteFont == null ? "Windows default" :
                string.Format("{0}, {1:0.##} pt, {2}", paletteFont.Name, paletteFont.SizeInPoints, paletteFont.Style);
        }

        private void ShowSaveError(Exception error)
        {
            MessageBox.Show(this, "Could not save the palette appearance: " + error.Message,
                Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing && paletteFont != null)
            {
                paletteFont.Dispose();
                paletteFont = null;
            }
        }
    }

    internal sealed class RadialMenu : Form
    {
        private const int CardWidth = 144;
        private const int CompactHeight = 42;
        private const int PreviewHeight = 104;
        private readonly Color transparent = Color.Magenta;
        private readonly List<Rectangle> cards = new List<Rectangle>();
        private readonly List<IntPtr> thumbnails = new List<IntPtr>();
        private readonly List<Bitmap> icons = new List<Bitmap>();
        private readonly List<Task<byte[]>> pendingFavicons = new List<Task<byte[]>>();
        private readonly WebsiteFavicons favicons = new WebsiteFavicons();
        private readonly Bitmap defaultIcon = SystemIcons.Application.ToBitmap();
        private List<MenuEntry> items = new List<MenuEntry>();
        private Point origin;
        private bool showPreviews;
        private string title = "", subtitle = "";
        private MenuEntry hovered;

        public PaletteTheme Theme { get; private set; }
        public Font PaletteFont { get; private set; }
        public event Action<string> IconLoadFailed;

        public RadialMenu()
        {
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            TopMost = true;
            BackColor = TransparencyKey = transparent;
            DoubleBuffered = true;
            AutoScaleMode = AutoScaleMode.None;
            Theme = PaletteTheme.Options[0];
        }

        public void ApplyAppearance(PaletteTheme theme, Font font)
        {
            Font previous = PaletteFont;
            PaletteFont = font == null ? null : (Font)font.Clone();
            Theme = theme;
            if (previous != null)
                previous.Dispose();
            Invalidate();
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= 0x08000000 | 0x00000080 | 0x00000020; // No activate, tool window, click-through.
                return cp;
            }
        }

        public void Display(Point cursor, List<MenuEntry> entries, Palette palette, int page, int pages, string teamsHint)
        {
            ReleaseVisuals();
            origin = cursor;
            items = entries;
            bool windows = palette == Palette.Windows;
            showPreviews = windows && entries.Count > 0;
            hovered = null;
            title = windows ? "Open windows" : palette == Palette.Teams ? "Recent Teams chats" :
                Pin.PaletteTitle(palette);
            subtitle = entries.Count == 0 ? (windows ? "No windows found" : teamsHint ?? "Configure via tray") :
                pages > 1 ? string.Format("Tab: {0}/{1}  |  Esc: cancel", page + 1, pages) :
                "Esc: cancel";

            Rectangle screen = Screen.FromPoint(cursor).WorkingArea;
            int cardHeight = showPreviews ? PreviewHeight : CompactHeight;
            int radiusX = showPreviews ? 212 : 168;
            int radiusY = showPreviews ? 184 : 168;
            int width = 2 * radiusX + CardWidth + 8;
            int height = 2 * radiusY + cardHeight + 8;
            Bounds = new Rectangle(
                Math.Max(screen.Left, Math.Min(cursor.X - width / 2, screen.Right - width)),
                Math.Max(screen.Top, Math.Min(cursor.Y - height / 2, screen.Bottom - height)),
                width, height);
            cards.Clear();
            foreach (PointF offset in CardOffsets(items.Count, !showPreviews && items.Count > 8))
                cards.Add(new Rectangle(
                    width / 2 + (int)Math.Round(radiusX * offset.X) - CardWidth / 2,
                    height / 2 + (int)Math.Round(radiusY * offset.Y) - cardHeight / 2,
                    CardWidth, cardHeight));
            if (!Visible)
                Show();
            bool invalidTeamsPhoto = false;
            for (int i = 0; i < items.Count; i++)
            {
                MenuEntry item = items[i];
                Task<byte[]> favicon;
                Bitmap icon = GetEntryIcon(item, out favicon);
                icons.Add(icon);
                pendingFavicons.Add(favicon);
                invalidTeamsPhoto |= item.TeamsPhoto != null && icon == null;
                if (windows)
                    thumbnails.Add(Native.ShowThumbnail(Handle, item.Window, PreviewBounds(cards[i])));
            }
            if (invalidTeamsPhoto && IconLoadFailed != null)
                IconLoadFailed("Some Teams photos could not be displayed. Using initials instead.");
            Invalidate();
        }

        // Clockwise from the top. Above 8 compact cards, evenly spaced angles push neighbours near the
        // top and bottom into each other, so the extras instead fill the gaps down the left and right sides.
        private static List<PointF> CardOffsets(int count, bool fillSides)
        {
            var offsets = new List<PointF>();
            if (!fillSides)
            {
                for (int i = 0; i < count; i++)
                {
                    double angle = -Math.PI / 2 + i * 2 * Math.PI / count;
                    offsets.Add(new PointF((float)Math.Cos(angle), (float)Math.Sin(angle)));
                }
                return offsets;
            }
            int right = (count - 1) / 2, left = count - 2 - right;
            double edge = Math.Sqrt(0.5);
            offsets.Add(new PointF(0, -1));
            AddSide(offsets, right, edge, 1);
            offsets.Add(new PointF(0, 1));
            AddSide(offsets, left, edge, -1);
            return offsets;
        }

        private static void AddSide(List<PointF> offsets, int count, double edge, int side)
        {
            for (int i = 0; i < count; i++)
            {
                double y = side * (-edge + 2 * edge * i / (count - 1));
                offsets.Add(new PointF((float)(side * Math.Sqrt(1 - y * y)), (float)y));
            }
        }

        private Bitmap GetEntryIcon(MenuEntry entry, out Task<byte[]> favicon)
        {
            favicon = null;
            if (entry.TeamsChat != null)
                return entry.TeamsPhoto == null ? null : PinnedIcon.LoadTeamsPhoto(entry.TeamsPhoto);
            Pin pin = entry.Pin;
            if (pin != null && pin.IconPath.Length > 0)
            {
                Bitmap custom;
                string error;
                if (PinnedIcon.TryLoad(pin.IconPath, out custom, out error))
                    return custom;
                if (IconLoadFailed != null)
                    IconLoadFailed("Using the default icon for \"" + entry.Label + "\": " + error);
            }
            if (pin != null && pin.Website != null)
                favicon = favicons.Get(pin.Website);
            using (Icon icon = pin == null ? Native.GetWindowIcon(entry.Window) :
                pin.Kind == Palette.Folders ? Native.GetPathIcon("folder", FileAttributes.Directory) :
                pin.Website == null ? Native.GetPathIcon(pin.Target) : Native.GetPathIcon(".url", FileAttributes.Normal))
                return icon == null ? null : icon.ToBitmap();
        }

        private static Rectangle PreviewBounds(Rectangle card)
        {
            return new Rectangle(card.X + 8, card.Y + 7, card.Width - 16, card.Height - 33);
        }

        private void ReleaseVisuals()
        {
            foreach (IntPtr thumbnail in thumbnails)
                if (thumbnail != IntPtr.Zero)
                    Native.DwmUnregisterThumbnail(thumbnail);
            thumbnails.Clear();
            foreach (Bitmap icon in icons)
                if (icon != null)
                    icon.Dispose();
            icons.Clear();
            pendingFavicons.Clear();
        }

        protected override void OnVisibleChanged(EventArgs e)
        {
            if (!Visible)
                ReleaseVisuals();
            base.OnVisibleChanged(e);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                ReleaseVisuals();
                defaultIcon.Dispose();
                if (PaletteFont != null)
                    PaletteFont.Dispose();
            }
            base.Dispose(disposing);
        }

        public MenuEntry HitTest(Point cursor)
        {
            if (Math.Abs(cursor.X - origin.X) < 12 && Math.Abs(cursor.Y - origin.Y) < 12)
                return null;
            Point local = PointToClient(cursor);
            for (int i = 0; i < cards.Count; i++)
                if (cards[i].Contains(local))
                    return items[i];
            return null;
        }

        public void UpdateHover()
        {
            for (int i = 0; i < pendingFavicons.Count; i++)
            {
                Task<byte[]> favicon = pendingFavicons[i];
                if (favicon == null || !favicon.IsCompleted)
                    continue;
                pendingFavicons[i] = null;
                if (favicon.IsFaulted)
                {
                    if (IconLoadFailed != null)
                        IconLoadFailed("Could not load a favicon for \"" + items[i].Label + "\": " +
                            favicon.Exception.GetBaseException().Message);
                    continue;
                }
                if (favicon.IsCanceled || favicon.Result == null)
                    continue;
                Bitmap icon = PinnedIcon.LoadFavicon(favicon.Result);
                if (icon == null)
                    continue;
                if (icons[i] != null)
                    icons[i].Dispose();
                icons[i] = icon;
                Invalidate(cards[i]);
            }
            MenuEntry next = HitTest(Cursor.Position);
            if (next != hovered)
            {
                hovered = next;
                Invalidate();
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            var center = new Rectangle((ClientSize.Width - 156) / 2, (ClientSize.Height - 94) / 2, 156, 94);
            DrawTile(e.Graphics, center, Theme.Tile);
            DrawText(e.Graphics, title, new Rectangle(center.X, center.Y + 5, center.Width, 24), Theme.Text);
            DrawText(e.Graphics, subtitle, new Rectangle(center.X, center.Y + 29, center.Width, 20), Theme.Hint);
            DrawText(e.Graphics, "0: Windows  1: Apps",
                new Rectangle(center.X, center.Y + 50, center.Width, 20), Theme.Hint);
            DrawText(e.Graphics, "2: Web  3: Teams",
                new Rectangle(center.X, center.Y + 69, center.Width, 20), Theme.Hint);
            for (int i = 0; i < items.Count; i++)
            {
                Rectangle card = cards[i];
                DrawTile(e.Graphics, card, items[i] == hovered ? Theme.Selected : Theme.Tile);
                if (showPreviews)
                {
                    Rectangle preview = PreviewBounds(card);
                    using (var shade = new SolidBrush(Theme.Preview))
                        e.Graphics.FillRectangle(shade, preview);
                    if (i >= thumbnails.Count || thumbnails[i] == IntPtr.Zero)
                        DrawText(e.Graphics, "No preview", preview, Theme.Hint);
                }
                int labelTop = showPreviews ? card.Bottom - 24 : card.Y + (card.Height - 22) / 2;
                int iconSize = showPreviews ? 16 : PinnedIcon.Size;
                int labelLeft = card.X + 13 + iconSize;
                Bitmap icon = i < icons.Count ? icons[i] : null;
                var iconBounds = new Rectangle(card.X + 9, labelTop + (22 - iconSize) / 2, iconSize, iconSize);
                if (items[i].TeamsChat == null)
                    e.Graphics.DrawImage(icon ?? defaultIcon, iconBounds);
                else
                    DrawTeamsAvatar(e.Graphics, iconBounds, icon, items[i].Label);
                DrawText(e.Graphics, items[i].Label,
                    new Rectangle(labelLeft, labelTop, card.Right - labelLeft - 8, 22), Theme.Text, TextFormatFlags.Left);
            }
        }

        private void DrawTeamsAvatar(Graphics graphics, Rectangle bounds, Bitmap photo, string label)
        {
            GraphicsState state = graphics.Save();
            try
            {
                graphics.SmoothingMode = SmoothingMode.AntiAlias;
                using (var fill = new SolidBrush(Color.FromArgb(78, 70, 145)))
                    graphics.FillEllipse(fill, bounds);
                if (photo != null)
                {
                    using (var shape = new GraphicsPath())
                    {
                        shape.AddEllipse(bounds);
                        graphics.SetClip(shape, CombineMode.Intersect);
                        graphics.DrawImage(photo, bounds);
                    }
                }
                else
                {
                    string[] words = label.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
                    string initials = StringInfo.GetNextTextElement(words[0]);
                    if (words.Length > 1)
                        initials += StringInfo.GetNextTextElement(words[1]);
                    DrawText(graphics, initials.ToUpperInvariant(), bounds, Color.White);
                }
            }
            finally { graphics.Restore(state); }
        }

        private void DrawTile(Graphics graphics, Rectangle rect, Color color)
        {
            using (var path = new GraphicsPath())
            {
                const int diameter = 16;
                path.AddArc(rect.X, rect.Y, diameter, diameter, 180, 90);
                path.AddArc(rect.Right - diameter, rect.Y, diameter, diameter, 270, 90);
                path.AddArc(rect.Right - diameter, rect.Bottom - diameter, diameter, diameter, 0, 90);
                path.AddArc(rect.X, rect.Bottom - diameter, diameter, diameter, 90, 90);
                path.CloseFigure();
                using (var brush = new SolidBrush(color))
                    graphics.FillPath(brush, path);
                using (var pen = new Pen(Theme.Outline))
                    graphics.DrawPath(pen, path);
            }
        }

        private void DrawText(Graphics graphics, string text, Rectangle rect, Color color,
            TextFormatFlags alignment = TextFormatFlags.HorizontalCenter)
        {
            TextRenderer.DrawText(graphics, text, PaletteFont ?? Font, rect, color, TextFormatFlags.NoPrefix |
                TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis |
                alignment | TextFormatFlags.VerticalCenter);
        }
    }

    internal sealed class PinsDialog : Form
    {
        private readonly ListBox pins = new ListBox { Dock = DockStyle.Fill, HorizontalScrollbar = true };
        private readonly Button resetIcon;
        private readonly Palette kind;
        private readonly Action<Pin[]> save;

        public PinsDialog(Palette kind, List<Pin> entries, Action<Pin[]> save)
        {
            this.kind = kind;
            this.save = save;
            bool websites = kind == Palette.Websites;
            Text = "Radient - " + Pin.PaletteTitle(kind).ToLowerInvariant();
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(680, 300);
            MinimumSize = new Size(480, 240);
            pins.Items.AddRange(entries.ToArray());

            var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, Padding = new Padding(6) };
            buttons.Controls.Add(MakeButton(websites ? "Add link..." : "Add path...", AddPin));
            if (kind == Palette.Folders)
                buttons.Controls.Add(MakeButton("Browse...", BrowseFolder));
            else if (!websites)
                buttons.Controls.Add(MakeButton("Browse...", BrowsePins));
            var rename = MakeButton("Rename...", RenamePin);
            var changeIcon = MakeButton("Change icon...", ChangeIcon);
            resetIcon = MakeButton("Reset icon", (sender, args) => SetIcon(""));
            var remove = MakeButton("Remove", (sender, args) =>
            {
                if (pins.SelectedIndex >= 0)
                    pins.Items.RemoveAt(pins.SelectedIndex);
            });
            var moveUp = MakeButton("Move up", (sender, args) => MovePin(-1));
            var moveDown = MakeButton("Move down", (sender, args) => MovePin(1));
            rename.Enabled = remove.Enabled = changeIcon.Enabled = resetIcon.Enabled = false;
            moveUp.Enabled = moveDown.Enabled = false;
            pins.SelectedIndexChanged += (sender, args) =>
            {
                var pin = pins.SelectedItem as Pin;
                rename.Enabled = remove.Enabled = changeIcon.Enabled = pin != null;
                resetIcon.Enabled = pin != null && pin.IconPath.Length > 0;
                moveUp.Enabled = pin != null && pins.SelectedIndex > 0;
                moveDown.Enabled = pin != null && pins.SelectedIndex < pins.Items.Count - 1;
            };
            pins.KeyDown += (sender, args) =>
            {
                if (args.Alt && (args.KeyCode == Keys.Up || args.KeyCode == Keys.Down))
                {
                    MovePin(args.KeyCode == Keys.Up ? -1 : 1);
                    args.Handled = args.SuppressKeyPress = true;
                }
            };
            buttons.Controls.Add(moveUp);
            buttons.Controls.Add(moveDown);
            buttons.Controls.Add(rename);
            buttons.Controls.Add(changeIcon);
            buttons.Controls.Add(resetIcon);
            buttons.Controls.Add(remove);
            buttons.Controls.Add(MakeButton("Save", Save));
            var cancel = MakeButton("Cancel", (sender, args) => Close());
            cancel.DialogResult = DialogResult.Cancel;
            buttons.Controls.Add(cancel);
            CancelButton = cancel;
            Controls.Add(pins);
            Controls.Add(buttons);
        }

        private static Button MakeButton(string text, EventHandler click)
        {
            var button = new Button { Text = text, AutoSize = true };
            button.Click += click;
            return button;
        }

        private void MovePin(int offset)
        {
            int index = pins.SelectedIndex;
            int target = index + offset;
            if (index < 0 || target < 0 || target >= pins.Items.Count)
                return;
            object pin = pins.Items[index];
            pins.BeginUpdate();
            pins.Items.RemoveAt(index);
            pins.Items.Insert(target, pin);
            pins.SelectedIndex = target;
            pins.EndUpdate();
        }

        private void AddPin(object sender, EventArgs args)
        {
            if (kind == Palette.Folders)
                Prompt("Add folder path", "Paste a full folder path or a shell:::{GUID} location:", "", AddNewPin);
            else if (kind == Palette.Websites)
                Prompt("Add website", "Paste the full URL (https:// or http://):", "", AddNewPin);
            else
                Prompt("Add app path", "Paste the full path to an .exe or .lnk file:", "", AddNewPin);
        }

        private void AddNewPin(string target)
        {
            var pin = new Pin(kind, target);
            if (kind == Palette.Folders && !pin.FolderExists())
                throw new ArgumentException("Choose an existing folder you can access.");
            if (!TryAddPin(pin))
                throw new ArgumentException(kind == Palette.Websites ? "That link is already pinned." : "That path is already pinned.");
        }

        private void RenamePin(object sender, EventArgs args)
        {
            int index = pins.SelectedIndex;
            if (index < 0)
                return;
            var pin = (Pin)pins.Items[index];
            bool website = kind == Palette.Websites;
            bool folder = kind == Palette.Folders;
            string defaultName = website ? "website host" : folder ? "folder name" : "file name";
            Prompt(website ? "Rename website" : folder ? "Rename folder" : "Rename pinned app",
                "Display name (leave blank to use the " + defaultName + "):",
                pin.Name, value =>
            {
                pins.Items[index] = new Pin(kind, pin.Target, value, pin.IconPath);
                pins.SelectedIndex = index;
            });
        }

        private void ChangeIcon(object sender, EventArgs args)
        {
            using (var picker = new OpenFileDialog
            {
                Title = "Choose a custom icon",
                Filter = "Icon images (*.svg;*.png;*.jpg;*.jpeg;*.ico)|*.svg;*.png;*.jpg;*.jpeg;*.ico"
            })
            {
                if (picker.ShowDialog(this) != DialogResult.OK)
                    return;
                Bitmap icon;
                string error;
                if (!PinnedIcon.TryLoad(picker.FileName, out icon, out error))
                {
                    MessageBox.Show(this, error, "Could not load custom icon", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
                icon.Dispose();
                SetIcon(picker.FileName);
            }
        }

        private void SetIcon(string path)
        {
            int index = pins.SelectedIndex;
            if (index < 0)
                return;
            var pin = (Pin)pins.Items[index];
            pins.Items[index] = new Pin(kind, pin.Target, pin.Name, path);
            pins.SelectedIndex = index;
            resetIcon.Enabled = path.Length > 0;
        }

        private void Prompt(string title, string label, string initial, Action<string> apply)
        {
            using (var dialog = new Form
            {
                Text = title, ClientSize = new Size(540, 105), StartPosition = FormStartPosition.CenterParent,
                FormBorderStyle = FormBorderStyle.FixedDialog, MaximizeBox = false, MinimizeBox = false,
                ShowInTaskbar = false
            })
            {
                var input = new TextBox { Left = 12, Top = 32, Width = 516, Text = initial };
                var ok = MakeButton("OK", (sender, args) =>
                {
                    try
                    {
                        apply(input.Text);
                        dialog.DialogResult = DialogResult.OK;
                    }
                    catch (ArgumentException error) { ShowInputError(dialog, error); }
                    catch (NotSupportedException error) { ShowInputError(dialog, error); }
                    catch (PathTooLongException error) { ShowInputError(dialog, error); }
                });
                ok.Location = new Point(370, 68);
                var cancel = MakeButton("Cancel", (sender, args) => dialog.Close());
                cancel.Location = new Point(450, 68);
                cancel.DialogResult = DialogResult.Cancel;
                dialog.Controls.Add(new Label { Left = 12, Top = 12, AutoSize = true, Text = label });
                dialog.Controls.Add(input);
                dialog.Controls.Add(ok);
                dialog.Controls.Add(cancel);
                dialog.AcceptButton = ok;
                dialog.CancelButton = cancel;
                dialog.ActiveControl = input;
                dialog.ShowDialog(this);
            }
        }

        private static void ShowInputError(IWin32Window owner, Exception error)
        {
            MessageBox.Show(owner, error.Message, "Invalid pin", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }

        private bool TryAddPin(Pin entry)
        {
            StringComparer comparer = kind == Palette.Websites ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
            foreach (Pin pin in pins.Items)
                if (comparer.Equals(pin.Target, entry.Target))
                    return false;
            pins.SelectedIndex = pins.Items.Add(entry);
            return true;
        }

        private void BrowsePins(object sender, EventArgs args)
        {
            using (var picker = new OpenFileDialog
            {
                Filter = "Apps and shortcuts (*.exe;*.lnk)|*.exe;*.lnk",
                Multiselect = true,
                DereferenceLinks = false
            })
            {
                if (picker.ShowDialog(this) != DialogResult.OK)
                    return;
                foreach (string path in picker.FileNames)
                    try { TryAddPin(new Pin(kind, path)); }
                    catch (ArgumentException error) { ShowInputError(this, error); }
                    catch (NotSupportedException error) { ShowInputError(this, error); }
                    catch (PathTooLongException error) { ShowInputError(this, error); }
            }
        }

        private void BrowseFolder(object sender, EventArgs args)
        {
            using (var picker = new FolderBrowserDialog { Description = "Choose a folder to pin.", ShowNewFolderButton = false })
            {
                if (picker.ShowDialog(this) != DialogResult.OK)
                    return;
                try { AddNewPin(picker.SelectedPath); }
                catch (ArgumentException error) { ShowInputError(this, error); }
                catch (NotSupportedException error) { ShowInputError(this, error); }
                catch (PathTooLongException error) { ShowInputError(this, error); }
            }
        }

        private void Save(object sender, EventArgs args)
        {
            try
            {
                var entries = new Pin[pins.Items.Count];
                pins.Items.CopyTo(entries, 0);
                save(entries);
                Close();
            }
            catch (IOException error) { ShowSaveError(error); }
            catch (UnauthorizedAccessException error) { ShowSaveError(error); }
        }

        private void ShowSaveError(Exception error)
        {
            string title = "Could not save " + Pin.PaletteTitle(kind).ToLowerInvariant();
            MessageBox.Show(this, error.Message, title, MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    internal static class Native
    {
        internal delegate IntPtr KeyboardProc(int code, IntPtr message, IntPtr data);
        private delegate bool EnumWindowsProc(IntPtr window, IntPtr data);

        [DllImport("kernel32.dll", CharSet = CharSet.Auto)]
        internal static extern IntPtr GetModuleHandle(string name);
        [DllImport("user32.dll", SetLastError = true)]
        internal static extern IntPtr SetWindowsHookEx(int type, KeyboardProc proc, IntPtr module, uint thread);
        [DllImport("user32.dll")]
        internal static extern bool UnhookWindowsHookEx(IntPtr handle);
        [DllImport("user32.dll")]
        internal static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr message, IntPtr data);
        [DllImport("user32.dll")]
        private static extern short GetAsyncKeyState(int key);
        [DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumWindowsProc proc, IntPtr data);
        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr window);
        [DllImport("user32.dll")]
        private static extern bool IsIconic(IntPtr window);
        [DllImport("user32.dll")]
        private static extern bool ShowWindowAsync(IntPtr window, int command);
        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr window);
        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")]
        private static extern IntPtr GetWindow(IntPtr window, uint command);
        [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
        private static extern int GetWindowLong(IntPtr window, int index);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowText(IntPtr window, System.Text.StringBuilder text, int length);
        [DllImport("dwmapi.dll")]
        private static extern int DwmGetWindowAttribute(IntPtr window, int attribute, out int value, int size);
        [DllImport("dwmapi.dll")]
        private static extern int DwmRegisterThumbnail(IntPtr destination, IntPtr source, out IntPtr thumbnail);
        [DllImport("dwmapi.dll")]
        internal static extern int DwmUnregisterThumbnail(IntPtr thumbnail);
        [DllImport("dwmapi.dll")]
        private static extern int DwmQueryThumbnailSourceSize(IntPtr thumbnail, out Size size);
        [DllImport("dwmapi.dll")]
        private static extern int DwmUpdateThumbnailProperties(IntPtr thumbnail, ref ThumbnailProperties properties);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr SendMessageTimeout(IntPtr window, uint message, IntPtr wParam, IntPtr lParam,
            uint flags, uint timeout, out IntPtr result);
        [DllImport("user32.dll", EntryPoint = "GetClassLongPtrW")]
        private static extern IntPtr GetClassLongPtr(IntPtr window, int index);
        [DllImport("user32.dll", EntryPoint = "GetClassLongW")]
        private static extern IntPtr GetClassLong(IntPtr window, int index);
        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr SHGetFileInfo(string path, uint attributes, out ShellFileInfo info,
            uint size, uint flags);
        [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern int SHParseDisplayName(string name, IntPtr context, out IntPtr item,
            uint attributeMask, out uint attributes);
        [DllImport("shell32.dll", ExactSpelling = true)]
        private static extern int SHGetNameFromIDList(IntPtr item, uint nameType, out IntPtr name);
        [DllImport("user32.dll")]
        private static extern bool DestroyIcon(IntPtr icon);
        [DllImport("user32.dll", SetLastError = true)]
        private static extern uint SendInput(uint count, Input[] inputs, int size);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct ShellFileInfo
        {
            public IntPtr Icon;
            public int IconIndex;
            public uint Attributes;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string DisplayName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] public string TypeName;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ThumbnailProperties
        {
            public uint Flags;
            public int Left, Top, Right, Bottom;
            public int SourceLeft, SourceTop, SourceRight, SourceBottom;
            public byte Opacity;
            public int Visible, SourceClientAreaOnly;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Input
        {
            public uint Type;
            public InputData Data;
        }

        [StructLayout(LayoutKind.Explicit)]
        private struct InputData
        {
            [FieldOffset(0)] public KeyboardInput Keyboard;
            [FieldOffset(0)] public MouseInput Mouse;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct KeyboardInput
        {
            public ushort Key, Scan;
            public uint Flags, Time;
            public UIntPtr Extra;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MouseInput
        {
            public int X, Y;
            public uint Data, Flags, Time;
            public UIntPtr Extra;
        }

        public static Icon GetWindowIcon(IntPtr window)
        {
            const uint getIcon = 0x7f;
            const uint abortIfHung = 0x0002;
            IntPtr icon;
            if (SendMessageTimeout(window, getIcon, new IntPtr(2), IntPtr.Zero, abortIfHung, 25, out icon) != IntPtr.Zero
                && icon == IntPtr.Zero)
                SendMessageTimeout(window, getIcon, new IntPtr(1), IntPtr.Zero, abortIfHung, 25, out icon);
            if (icon == IntPtr.Zero)
                icon = IntPtr.Size == 8 ? GetClassLongPtr(window, -14) : GetClassLong(window, -14);
            if (icon == IntPtr.Zero)
                return null;

            return CloneIcon(icon);
        }

        public static string GetShellFolderLabel(string path)
        {
            const uint folder = 0x20000000; // SFGAO_FOLDER
            IntPtr item;
            uint attributes;
            int result = SHParseDisplayName(path, IntPtr.Zero, out item, folder, out attributes);
            try
            {
                if (result < 0 || item == IntPtr.Zero || (attributes & folder) == 0)
                    return null;
                IntPtr name;
                result = SHGetNameFromIDList(item, 0, out name);
                try
                {
                    return result < 0 ? path : Marshal.PtrToStringUni(name) ?? path;
                }
                finally { Marshal.FreeCoTaskMem(name); }
            }
            finally { Marshal.FreeCoTaskMem(item); }
        }

        public static Icon GetPathIcon(string path, FileAttributes attributes = 0)
        {
            const uint icon = 0x100;
            const uint useFileAttributes = 0x10;
            uint flags = attributes != 0 ? icon | useFileAttributes : icon;
            ShellFileInfo info;
            if (SHGetFileInfo(path, (uint)attributes, out info, (uint)Marshal.SizeOf(typeof(ShellFileInfo)), flags) == IntPtr.Zero
                || info.Icon == IntPtr.Zero)
                return null;

            try { return CloneIcon(info.Icon); }
            finally { DestroyIcon(info.Icon); }
        }

        private static Icon CloneIcon(IntPtr icon)
        {
            using (Icon borrowed = Icon.FromHandle(icon))
                return (Icon)borrowed.Clone();
        }

        public static IntPtr ShowThumbnail(IntPtr destination, IntPtr source, Rectangle slot)
        {
            IntPtr thumbnail;
            if (IsIconic(source) || DwmRegisterThumbnail(destination, source, out thumbnail) != 0)
                return IntPtr.Zero;

            Size sourceSize;
            if (DwmQueryThumbnailSourceSize(thumbnail, out sourceSize) == 0 &&
                sourceSize.Width > 0 && sourceSize.Height > 0)
            {
                double scale = Math.Min((double)slot.Width / sourceSize.Width, (double)slot.Height / sourceSize.Height);
                int width = Math.Max(1, (int)Math.Round(sourceSize.Width * scale));
                int height = Math.Max(1, (int)Math.Round(sourceSize.Height * scale));
                int x = slot.X + (slot.Width - width) / 2;
                int y = slot.Y + (slot.Height - height) / 2;
                var properties = new ThumbnailProperties
                {
                    Flags = 0x01 | 0x08, // Destination rectangle and visibility.
                    Left = x, Top = y, Right = x + width, Bottom = y + height,
                    Visible = 1
                };
                if (DwmUpdateThumbnailProperties(thumbnail, ref properties) == 0)
                    return thumbnail;
            }

            DwmUnregisterThumbnail(thumbnail);
            return IntPtr.Zero;
        }

        public static bool ModifierPressed()
        {
            return (GetAsyncKeyState(0x10) & 0x8000) != 0 || (GetAsyncKeyState(0x11) & 0x8000) != 0 ||
                (GetAsyncKeyState(0x12) & 0x8000) != 0 || (GetAsyncKeyState(0x5B) & 0x8000) != 0 ||
                (GetAsyncKeyState(0x5C) & 0x8000) != 0;
        }

        public static bool TypeScanCode(ushort scan)
        {
            const uint scanCodeFlag = 0x0008;
            const uint keyUpFlag = 0x0002;
            var down = new Input
            {
                Type = 1,
                Data = new InputData { Keyboard = new KeyboardInput { Scan = scan, Flags = scanCodeFlag } }
            };
            var up = down;
            up.Data.Keyboard.Flags |= keyUpFlag;
            return SendInput(2, new[] { down, up }, Marshal.SizeOf(typeof(Input))) == 2;
        }

        public static List<MenuEntry> OpenWindows()
        {
            var entries = new List<MenuEntry>();
            EnumWindows((window, data) =>
            {
                if (!IsWindowVisible(window))
                    return true;
                int style = GetWindowLong(window, -20);
                if ((style & 0x80) != 0 || (style & 0x08000000) != 0 ||
                    ((style & 0x40000) == 0 && GetWindow(window, 4) != IntPtr.Zero))
                    return true;
                int cloaked;
                if (DwmGetWindowAttribute(window, 14, out cloaked, sizeof(int)) == 0 && cloaked != 0)
                    return true;
                var title = new System.Text.StringBuilder(512);
                if (GetWindowText(window, title, title.Capacity) != 0)
                    entries.Add(new MenuEntry(title.ToString(), window));
                return true;
            }, IntPtr.Zero);
            return entries;
        }

        public static bool ActivateWindow(IntPtr window)
        {
            if (IsIconic(window))
                ShowWindowAsync(window, 9);
            return SetForegroundWindow(window) || GetForegroundWindow() == window;
        }
    }
}
