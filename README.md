# Radient

Radient is a Windows tray app that opens a radial switcher around your cursor.
It uses Windows PowerShell 5.1 and WinForms on .NET Framework 4.8 or later. On the first run, it downloads the SVG renderer and its dependencies from NuGet and caches them locally. Later runs use the cached copies.

From the project directory, run:

```powershell
powershell.exe -NoProfile -STA -File .\Start-Radient.ps1
```

### Optional: add `radient` to your PowerShell profile

In the PowerShell host where you want to use the commands, create the profile if needed and open it:

```powershell
if (!(Test-Path -LiteralPath $PROFILE)) {
    New-Item -ItemType File -Path $PROFILE -Force | Out-Null
}
notepad $PROFILE
```

Paste the function below at the end of the profile. Replace `C:\path\to\radient` with the full path to the folder containing `Start-Radient.ps1`. If you already have a `radient` function, replace it rather than adding a second copy.

```powershell
function radient {
    if ($args.Count -gt 1 -or ($args.Count -eq 1 -and $args[0] -ne '--end')) {
        throw 'Usage: radient [--end]'
    }

    $ending = $args.Count -eq 1
    $project = 'C:\path\to\radient'
    $launcher = Join-Path $project 'Start-Radient.ps1'
    $signal = $null
    if ([Threading.EventWaitHandle]::TryOpenExisting('Local\Radient.Exit', [ref]$signal)) {
        try {
            if ($ending) {
                if (!$signal.Set()) { throw 'Could not signal Radient to exit.' }
                Write-Output 'Radient shutdown requested.'
            } else {
                Write-Output 'Radient is already running.'
            }
        } finally {
            $signal.Dispose()
        }
        return
    }

    $sessionId = [Diagnostics.Process]::GetCurrentProcess().SessionId
    $launcherPattern = '(?i)(?:^|\s)-File\s+"' + [regex]::Escape($launcher) + '"\s*$'
    $starting = Get-CimInstance Win32_Process -Filter "Name='powershell.exe' AND SessionId=$sessionId" -ErrorAction Stop |
        Where-Object { $_.CommandLine -match $launcherPattern }
    if ($starting) {
        if ($ending) {
            foreach ($process in $starting) {
                Stop-Process -Id $process.ProcessId -ErrorAction Stop
            }
            Write-Output 'Radient stopped.'
        } else {
            Write-Output 'Radient is already starting.'
        }
        return
    }

    $instance = $null
    if ([Threading.Mutex]::TryOpenExisting('Local\Radient.WindowSwitcher', [ref]$instance)) {
        $instance.Dispose()
        Write-Warning 'An older copy of Radient is running. Exit it from the tray, then run radient again.'
        return
    }
    if ($ending) {
        Write-Output 'Radient is not running.'
        return
    }
    if (!(Test-Path -LiteralPath $launcher -PathType Leaf)) {
        throw "Radient launcher not found: $launcher"
    }

    $logDirectory = Join-Path $env:LOCALAPPDATA 'Radient'
    [void](New-Item -ItemType Directory -Path $logDirectory -Force -ErrorAction Stop)
    $errorLog = Join-Path $logDirectory 'launcher-errors.log'
    $powershell = Join-Path $env:WINDIR 'System32\WindowsPowerShell\v1.0\powershell.exe'
    $process = Start-Process -FilePath $powershell -ArgumentList "-NoProfile -STA -File `"$launcher`"" `
        -WorkingDirectory $project -WindowStyle Hidden -RedirectStandardError $errorLog -PassThru -ErrorAction Stop
    Write-Output "Radient starting in the background (PID $($process.Id)). Startup errors: $errorLog"
}
```

Save the profile and open a new PowerShell window, or run `. $PROFILE` to reload it. Run `radient` to start the tray app in the background and `radient --end` to stop it without closing PowerShell. If the tray icon does not appear, check `%LOCALAPPDATA%\Radient\launcher-errors.log`.

### Using Radient

Radient uses its radial star icon in the tray and its configuration windows. If you create a Windows shortcut for Radient, open **Properties**, choose **Change Icon**, and select [Radient.ico](./Radient.ico).

- **Tap backtick** (`` ` ``) to type normally. Shortcuts that start with Shift, Ctrl, Alt, or the Windows key pass through.
- **Hold backtick** for about 200 ms to see open windows with app icons and live previews. Minimized windows and windows that Windows can't preview still show an icon and title. Point at a tile and release backtick to switch.
- **Press `1` while holding backtick** to see pinned apps with 32-pixel icons. Point at a tile and release to launch it. If Windows doesn't supply an icon, Radient shows a generic one.
- **Press `2` while holding backtick** to see websites. Point at a link and release backtick to open it in your default browser.
- **Press `3` while holding backtick** to see up to 12 recent Teams chats. Point at a chat and release backtick to open it.
- **Press `4` while holding backtick** to see pinned folders. Point at a folder and release backtick to open it in File Explorer.
- Switch between palettes without releasing backtick: **`0`** for open windows, **`1`** for apps, **`2`** for websites, **`3`** for Teams chats, and **`4`** for folders.
- Press **Tab** while holding backtick to cycle through pages (8 windows or 12 apps, websites, or folders per page), or **Esc** to cancel. Releasing away from a tile also cancels.

Right-click the Radient notification-area icon and choose **Configure pinned apps...**. Choose **Browse...** to pick `.exe` or `.lnk` files, or **Add path...** to paste a full path. To pin a Windows app execution alias without opening its folder, paste a path such as `%LOCALAPPDATA%\Microsoft\WindowsApps\ms-teams.exe`. Select a pin and choose **Rename...** to change its Radient label (leave it blank to restore the file name). Use **Move up** / **Move down** (or Alt+Up / Alt+Down) to reorder pins; the palette shows them in this order. Choose **Save** to apply changes. The same tray menu lets you exit Radient.

To manage links, right-click the tray icon and choose **Configure websites...**. Choose **Add link...**, paste an `https://` or `http://` address, and choose **Save**. You can rename, reorder, and remove links just like apps. A link uses its website host as its label until you rename it.

To pin folders, right-click the tray icon and choose **Configure folders...**. Choose **Browse...** to select a folder or **Add path...** to paste its full path. You can rename, reorder, and remove folders just like apps. Choose **Save** to apply your changes.

**Add path...** also accepts Windows shell folder locations. For example, paste `shell:::{20D04FE0-3AEA-1069-A2D8-08002B30309D}` to pin **This PC**.

Select an app, website, or folder and choose **Change icon...** to use an SVG, PNG, JPEG (`.jpg` or `.jpeg`), or ICO file, or **Reset icon** to restore the automatic icon. Radient stores the file path, not a copy; if the file is moved or deleted, it falls back to the automatic icon. SVG files cannot load external resources.

Website tiles without a custom icon try the site's `/favicon.ico` in the background. Radient requests only that icon path, not the pinned page, and caches the result until you restart it. Sites without a supported icon at that path keep the generic website icon.

To style all five palettes, right-click the tray icon and choose **Appearance...**. Choose **Original**, **Light**, **Midnight**, or **High contrast** and use **Choose font...** to adjust the typeface, size, bold, or italic. The dialog previews normal and selected tiles. Choose **Save** to apply the appearance immediately or **Reset defaults** and **Save** to restore the original style. Settings are saved for your Windows account.

### Teams webhook setup

Right-click the Radient tray icon, choose **Configure Teams webhook...**, paste the Power Automate trigger URL, and choose **Save**. Leave the field blank and save to disable it. The URL is masked and stored encrypted for your Windows account in `%LOCALAPPDATA%\Radient\teams-webhook.dat`, outside the repository. Treat a signed URL like a password; only use it for work chat data if your organization permits that access model. Radient does not acquire an OAuth token for the webhook.

Radient sends an HTTPS `POST` with `{"type":"message","attachments":[]}`. Set the flow's **Response** action to status `200` with `Content-Type: application/json` and set **Body** to the body of the Teams **List chats** action (`body('List_chats')` if that is the action's internal name). No reshaping is needed. The relevant fields look like this:

```json
{
  "value": [
    { "id": "19:example@thread.v2", "topic": "Example chat" }
  ]
}
```

Radient displays the first 12 chats in the order returned by the flow; it does not sort by `lastUpdatedDateTime`, which does not track new messages. It uses chat topics for labels and conversation IDs for Teams links. The **List chats** action does not provide participant names, so chats without a topic (including 1:1 chats) appear as **Unnamed chat** with their position. An empty `value` array displays **No recent chats**.

For a photo, add an optional `photo` property to a chat in `value`. Use the base64 `$content` from the Office 365 Users **Get user photo (V2)** action, not the whole body or a URL. For a 1:1 chat, look up the other participant's `userId`. Omit `photo` or use `null` for missing photos and groups. Radient shows initials without a usable photo, accepts JPEG or PNG up to 96 KiB and 1024 pixels per side, and does not save photos to disk. Only return names and photos through a webhook approved for that data.

Radient refreshes in the background at startup, after you change the URL, and the next time you open the Teams palette after the cache is five minutes old. It keeps the last successful list in memory if a refresh fails. An open palette never changes underneath your pointer: if the first fetch is still loading, close and reopen it. Chat links open the Teams desktop app when Windows has registered its handler, otherwise they open via HTTPS.

The hotkey is the physical key above Tab (to the left of `1` on UK and US keyboards). A quick tap types whatever your active layout assigns to that key. After updating Radient, exit the running copy from the tray and rerun the script to apply the change. Windows can prevent Radient from typing into elevated apps or activating certain windows.
