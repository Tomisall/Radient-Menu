$ErrorActionPreference = 'Stop'

if ($PSVersionTable.PSEdition -ne 'Desktop' -or
    [Threading.Thread]::CurrentThread.ApartmentState -ne 'STA') {
    & "$env:WINDIR\System32\WindowsPowerShell\v1.0\powershell.exe" `
        -NoProfile -STA -File $PSCommandPath
    exit $LASTEXITCODE
}

Add-Type -AssemblyName System.IO.Compression
$manifest = Import-PowerShellDataFile -LiteralPath (Join-Path $PSScriptRoot 'Svg-Packages.psd1')
$packages = foreach ($package in $manifest.Packages) {
    $name = $package.Id.ToLowerInvariant()
    $folder = Join-Path $env:LOCALAPPDATA "Radient\packages\$name\$($package.Version)"
    $dll = Join-Path $folder (Split-Path -Leaf $package.Asset)
    if (!(Test-Path -LiteralPath $dll -PathType Leaf)) {
        [void](New-Item -ItemType Directory -Path $folder -Force)
        $url = "https://api.nuget.org/v3-flatcontainer/$name/$($package.Version)/$name.$($package.Version).nupkg"
        $zip = [IO.Path]::GetTempFileName()
        $stage = $dll + '.' + [Guid]::NewGuid().ToString('N') + '.tmp'
        try {
            Invoke-WebRequest -UseBasicParsing -Uri $url -OutFile $zip -TimeoutSec 30
            $stream = [IO.File]::OpenRead($zip)
            try {
                $archive = [IO.Compression.ZipArchive]::new($stream)
                try {
                    $entry = $archive.GetEntry($package.Asset.Replace('\', '/'))
                    if ($null -eq $entry) { throw "The $($package.Id) package does not contain $($package.Asset)." }
                    $inputStream = $entry.Open()
                    try {
                        $outputStream = [IO.File]::Create($stage)
                        try { $inputStream.CopyTo($outputStream) } finally { $outputStream.Dispose() }
                    } finally { $inputStream.Dispose() }
                } finally { $archive.Dispose() }
            } finally { $stream.Dispose() }
            Move-Item -LiteralPath $stage -Destination $dll -Force
        } finally {
            Remove-Item -LiteralPath $zip
            if (Test-Path -LiteralPath $stage) { Remove-Item -LiteralPath $stage }
        }
    }
    [void][Reflection.Assembly]::LoadFrom($dll)
    $dll
}

$references = @('System.dll', 'System.Core.dll', 'System.Drawing.dll', 'System.Windows.Forms.dll', 'System.Xml.dll',
    'System.Net.Http.dll', 'System.Security.dll', 'System.Web.Extensions.dll')
Add-Type -LiteralPath (Join-Path $PSScriptRoot 'Radient.cs') -ReferencedAssemblies ($references + $packages)
[Radient.Switcher]::Run((Join-Path $PSScriptRoot 'Radient.ico'))