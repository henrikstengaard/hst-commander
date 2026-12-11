# Installs the Hst Commander TUI for the current user on Windows from a GitHub release, and adds it to the user's
# path, e.g. in PowerShell:
#   irm https://github.com/henrikstengaard/hst-commander/releases/latest/download/install.ps1 | iex
# With options:
#   & ([scriptblock]::Create((irm https://github.com/henrikstengaard/hst-commander/releases/latest/download/install.ps1))) -Smb
#
# Options:
#   -Smb              also installs the SMB plugin
#   -SmbOnly          only installs the SMB plugin (e.g. for the GUI)
#   -Version <tag>    installs the release with the tag, e.g. 1.0.190 (also a prerelease), instead of the latest
#   -InstallTerminal  installs Windows Terminal with winget without asking when it's missing
#   -NoTerminal       doesn't set up Windows Terminal (no profile, no question), the shortcut starts the TUI directly
#   -Uninstall        removes the TUI, its path entry, Start menu shortcut and Windows Terminal profile (the settings
#                     and plugins in ~\.hst-commander are kept)
#
# The TUI is installed in %LOCALAPPDATA%\hst-commander\tui, which is added to the user's path. The SMB plugin is
# installed in ~\.hst-commander\plugins. Installing again updates them. Runs in Windows PowerShell 5.1 and PowerShell 7;
# it never exits the shell it's run in (with iex), errors are thrown.
#
# The TUI shows true color in Windows Terminal, but only 16 colors in the classic console, whichever shell starts it.
# So the TUI gets a Windows Terminal profile (a fragment, shown in its new tab menu) and a Start menu shortcut opening
# it in Windows Terminal. When Windows Terminal is missing, e.g. on Windows 10, it's offered to install it with winget.
param(
    [switch]$Smb,
    [switch]$SmbOnly,
    [string]$Version,
    [switch]$InstallTerminal,
    [switch]$NoTerminal,
    [switch]$Uninstall
)

$ErrorActionPreference = 'Stop'
# the progress bar makes downloads slow in Windows PowerShell 5.1
$ProgressPreference = 'SilentlyContinue'

function Install-HstCommander
{
    param([bool]$InstallTui, [bool]$InstallSmb, [string]$Tag, [bool]$Remove, [bool]$Terminal, [bool]$InstallWt)

    $repository = 'henrikstengaard/hst-commander'
    $installDir = Join-Path $env:LOCALAPPDATA 'hst-commander\tui'
    $exe = 'hst.commander.exe'
    $pluginsDir = Join-Path $env:USERPROFILE '.hst-commander\plugins'
    $pluginName = 'Hst.Commander.Plugins.Smb'

    if ($env:OS -ne 'Windows_NT')
    {
        throw 'install.ps1 is for Windows; on macOS and Linux run install.sh with bash'
    }

    if ($Remove)
    {
        Set-UserPath -Remove $installDir | Out-Null
        Remove-TuiShortcutAndProfile
        if (Test-Path $installDir)
        {
            Remove-Item -Recurse -Force $installDir
        }
        Write-Host 'Hst Commander TUI has been uninstalled. Settings and plugins in ~\.hst-commander are kept.'
        return
    }

    # github needs tls 1.2, which Windows PowerShell 5.1 doesn't always use by default
    [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12

    # the architecture of Windows, also when PowerShell runs emulated (x64 on arm64) or as a 32-bit process
    $arch = $env:PROCESSOR_ARCHITEW6432
    if (-not $arch)
    {
        $arch = $env:PROCESSOR_ARCHITECTURE
    }
    $arch = switch ($arch)
    {
        'AMD64' { 'x64' }
        'ARM64' { 'arm64' }
        'x86' { 'x86' }
        default { throw "Hst Commander isn't released for $arch" }
    }

    $releaseUrl = if ($Tag) { "https://api.github.com/repos/$repository/releases/tags/$Tag" } else { "https://api.github.com/repos/$repository/releases/latest" }
    try
    {
        $release = Invoke-RestMethod -Uri $releaseUrl -UseBasicParsing
    }
    catch
    {
        throw "Release $(if ($Tag) { $Tag } else { 'latest' }) wasn't found ($releaseUrl): $($_.Exception.Message)"
    }
    $Tag = $release.tag_name

    $work = Join-Path ([IO.Path]::GetTempPath()) ('hst-commander-install-' + [Guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $work | Out-Null
    try
    {
        if ($InstallTui)
        {
            $asset = Get-ReleaseAsset $release "_tui_windows_$($arch)_portable.zip"
            Write-Host "Downloading Hst Commander TUI $Tag for Windows $arch"
            $zip = Join-Path $work 'tui.zip'
            Invoke-WebRequest -Uri $asset.browser_download_url -OutFile $zip -UseBasicParsing
            $files = Join-Path $work 'tui'
            Expand-Archive -Path $zip -DestinationPath $files
            if (-not (Test-Path (Join-Path $files $exe)))
            {
                throw "$($asset.name) has no $exe"
            }

            if (Test-Path $installDir)
            {
                try
                {
                    Remove-Item -Recurse -Force $installDir
                }
                catch
                {
                    throw "Hst Commander TUI in $installDir couldn't be replaced, quit it and install again: $($_.Exception.Message)"
                }
            }
            New-Item -ItemType Directory -Force -Path (Split-Path $installDir) | Out-Null
            Move-Item -Path $files -Destination $installDir
            Write-Host "Installed Hst Commander TUI $Tag in $installDir"
            if (Set-UserPath -Add $installDir)
            {
                Write-Host "Added $installDir to the path"
            }
        }

        if ($InstallSmb)
        {
            $asset = Get-ReleaseAsset $release '_smb-plugin.zip'
            Write-Host "Downloading the SMB plugin $Tag"
            $zip = Join-Path $work 'smb-plugin.zip'
            Invoke-WebRequest -Uri $asset.browser_download_url -OutFile $zip -UseBasicParsing
            $files = Join-Path $work 'smb'
            Expand-Archive -Path $zip -DestinationPath $files
            $pluginFiles = Join-Path $files $pluginName
            if (-not (Test-Path (Join-Path $pluginFiles "$pluginName.dll")))
            {
                throw "$($asset.name) has no $pluginName"
            }
            # the source of SMBLibrary is kept with the plugin
            Get-ChildItem -Path $files -Filter 'SMBLibrary-source-*.zip' | Move-Item -Destination $pluginFiles

            $pluginDir = Join-Path $pluginsDir $pluginName
            if (Test-Path $pluginDir)
            {
                try
                {
                    Remove-Item -Recurse -Force $pluginDir
                }
                catch
                {
                    throw "The SMB plugin in $pluginDir couldn't be replaced, quit Hst Commander and install again: $($_.Exception.Message)"
                }
            }
            New-Item -ItemType Directory -Force -Path $pluginsDir | Out-Null
            Move-Item -Path $pluginFiles -Destination $pluginDir
            Write-Host "Installed the SMB plugin $Tag in $pluginDir"
        }
    }
    finally
    {
        Remove-Item -Recurse -Force $work -ErrorAction SilentlyContinue
    }

    if ($InstallTui)
    {
        $wt = Set-TuiTerminal -InstallDir $installDir -Exe $exe -Terminal $Terminal -InstallWt $InstallWt
        if ($wt)
        {
            Write-Host 'Start it from the Start menu (Hst Commander TUI) or the Hst Commander profile in Windows Terminal, for true color,'
            Write-Host 'or with hst.commander (open a new terminal for the path to take effect)'
        }
        else
        {
            Write-Host 'Start it from the Start menu (Hst Commander TUI) or with hst.commander (open a new terminal for the path to take effect)'
        }
    }
}

# the guid of the TUI's Windows Terminal profile, also in packaging\windows\setup.iss
function Get-TerminalProfileGuid
{
    '{218ceaaa-0020-45c9-ac22-fcd32ba69a35}'
}

function Get-TerminalFragmentDir
{
    Join-Path $env:LOCALAPPDATA 'Microsoft\Windows Terminal\Fragments\Hst Commander'
}

function Get-TuiShortcutPath
{
    Join-Path ([Environment]::GetFolderPath('Programs')) 'Hst Commander TUI.lnk'
}

# sets up starting the TUI in Windows Terminal, offering to install it, and the Start menu shortcut. Never throws: the
# TUI is installed already. Returns the path of wt.exe when the shortcut starts the TUI in Windows Terminal.
function Set-TuiTerminal
{
    param([string]$InstallDir, [string]$Exe, [bool]$Terminal, [bool]$InstallWt)

    $exePath = Join-Path $InstallDir $Exe
    $wt = $null
    try
    {
        if ($Terminal)
        {
            Set-TerminalProfile -ExePath $exePath
            $wt = Find-WindowsTerminal
            if (-not $wt)
            {
                $wt = Install-WindowsTerminal -Ask (-not $InstallWt)
            }
        }
        else
        {
            # a profile of an earlier install would start it in Windows Terminal anyway
            $fragmentDir = Get-TerminalFragmentDir
            if (Test-Path $fragmentDir)
            {
                Remove-Item -Recurse -Force $fragmentDir
            }
        }
    }
    catch
    {
        Write-Warning "Windows Terminal couldn't be set up: $($_.Exception.Message)"
        $wt = $null
    }

    try
    {
        Set-StartMenuShortcut -ExePath $exePath -WtPath $wt
    }
    catch
    {
        Write-Warning "The Start menu shortcut couldn't be created: $($_.Exception.Message)"
    }
    $wt
}

# the path of Windows Terminal's wt.exe, or null when it isn't installed. Its app execution alias may not be on the
# path of this session yet, e.g. right after installing it.
function Find-WindowsTerminal
{
    $command = Get-Command 'wt.exe' -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($command)
    {
        return $command.Source
    }
    $alias = Join-Path $env:LOCALAPPDATA 'Microsoft\WindowsApps\wt.exe'
    if (Test-Path $alias)
    {
        return $alias
    }
    $null
}

# installs Windows Terminal with winget, asking first when Ask is set. Returns the path of wt.exe, or null when it
# wasn't installed.
function Install-WindowsTerminal
{
    param([bool]$Ask)

    $winget = Get-Command 'winget.exe' -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    if (-not $winget)
    {
        Write-Host 'Windows Terminal isn''t installed, so the TUI shows only 16 colors in the classic console. Install Windows Terminal from the Microsoft Store for true color.'
        return $null
    }

    if ($Ask)
    {
        $interactive = [Environment]::UserInteractive -and -not [Console]::IsInputRedirected
        if (-not $interactive)
        {
            Write-Host 'Windows Terminal isn''t installed, so the TUI shows only 16 colors in the classic console. Install it with: winget install --id Microsoft.WindowsTerminal -e'
            return $null
        }
        Write-Host 'Windows Terminal isn''t installed, so the TUI shows only 16 colors in the classic console.'
        $answer = Read-Host 'Install Windows Terminal with winget for true color? [Y/n]'
        if ($answer -and $answer.Trim() -notmatch '^(y|yes)$')
        {
            return $null
        }
    }

    Write-Host 'Installing Windows Terminal with winget'
    & $winget.Source install --id Microsoft.WindowsTerminal -e --source winget --accept-package-agreements --accept-source-agreements
    if ($LASTEXITCODE -ne 0)
    {
        Write-Warning "winget couldn't install Windows Terminal (exit code $LASTEXITCODE)"
    }
    Find-WindowsTerminal
}

# writes the TUI's Windows Terminal profile as a fragment, which Windows Terminal adds to its profiles (also when
# it's installed later)
function Set-TerminalProfile
{
    param([string]$ExePath)

    $fragment = [ordered]@{
        profiles = @(
            [ordered]@{
                guid = Get-TerminalProfileGuid
                name = 'Hst Commander'
                commandline = "`"$ExePath`""
                icon = $ExePath
                startingDirectory = '%USERPROFILE%'
                tabTitle = 'Hst Commander'
                suppressApplicationTitle = $true
            }
        )
    }
    $fragmentDir = Get-TerminalFragmentDir
    New-Item -ItemType Directory -Force -Path $fragmentDir | Out-Null
    $json = ConvertTo-Json -InputObject $fragment -Depth 5
    # utf-8 without bom, which Windows PowerShell 5.1's Set-Content -Encoding UTF8 would add
    [IO.File]::WriteAllText((Join-Path $fragmentDir 'hst-commander.json'), $json, (New-Object Text.UTF8Encoding $false))
    Write-Host "Added the Hst Commander profile to Windows Terminal"
}

# creates the Start menu shortcut, starting the TUI in Windows Terminal when its path is given
function Set-StartMenuShortcut
{
    param([string]$ExePath, [string]$WtPath)

    $shell = New-Object -ComObject WScript.Shell
    try
    {
        $shortcut = $shell.CreateShortcut((Get-TuiShortcutPath))
        if ($WtPath)
        {
            # the exe instead of the profile, which a running Windows Terminal doesn't know until it's restarted
            $shortcut.TargetPath = $WtPath
            $shortcut.Arguments = "new-tab --title `"Hst Commander`" --suppressApplicationTitle -d `"$env:USERPROFILE`" `"$ExePath`""
        }
        else
        {
            $shortcut.TargetPath = $ExePath
            $shortcut.Arguments = ''
        }
        $shortcut.IconLocation = "$ExePath,0"
        $shortcut.WorkingDirectory = $env:USERPROFILE
        $shortcut.Description = 'Hst Commander TUI'
        $shortcut.Save()
    }
    finally
    {
        [Runtime.InteropServices.Marshal]::ReleaseComObject($shell) | Out-Null
    }
}

function Remove-TuiShortcutAndProfile
{
    $shortcut = Get-TuiShortcutPath
    if (Test-Path $shortcut)
    {
        Remove-Item -Force $shortcut
    }
    $fragmentDir = Get-TerminalFragmentDir
    if (Test-Path $fragmentDir)
    {
        Remove-Item -Recurse -Force $fragmentDir
    }
}

# the release's file ending with the suffix
function Get-ReleaseAsset
{
    param($Release, [string]$Suffix)

    $asset = $Release.assets | Where-Object { $_.name.EndsWith($Suffix) } | Select-Object -First 1
    if (-not $asset)
    {
        throw "Release $($Release.tag_name) has no file ending with '$Suffix'"
    }
    $asset
}

# adds a directory to or removes it from the user's path in the registry (keeping its unexpanded variables, like
# %USERPROFILE%) and in this session, and tells running programs (e.g. Explorer) the environment changed. Returns
# whether the path changed.
function Set-UserPath
{
    param([string]$Add, [string]$Remove)

    $key = [Microsoft.Win32.Registry]::CurrentUser.OpenSubKey('Environment', $true)
    try
    {
        $path = [string]$key.GetValue('Path', '', [Microsoft.Win32.RegistryValueOptions]::DoNotExpandEnvironmentNames)
        $entries = @($path -split ';' | Where-Object { $_ })
        $directory = if ($Add) { $Add } else { $Remove }
        $others = @($entries | Where-Object { $_.TrimEnd('\') -ne $directory.TrimEnd('\') })
        $newEntries = if ($Add) { $others + $directory } else { $others }
        if ($newEntries.Count -eq $entries.Count)
        {
            return $false
        }
        $key.SetValue('Path', ($newEntries -join ';'), [Microsoft.Win32.RegistryValueKind]::ExpandString)
    }
    finally
    {
        $key.Close()
    }

    $sessionEntries = @($env:Path -split ';' | Where-Object { $_ -and $_.TrimEnd('\') -ne $directory.TrimEnd('\') })
    if ($Add)
    {
        $sessionEntries += $directory
    }
    $env:Path = $sessionEntries -join ';'

    if (-not ('HstCommanderInstall.Environment' -as [type]))
    {
        Add-Type -Namespace HstCommanderInstall -Name Environment -MemberDefinition @'
[DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
public static extern IntPtr SendMessageTimeout(IntPtr hWnd, uint msg, UIntPtr wParam, string lParam, uint flags,
    uint timeout, out UIntPtr result);
'@
    }
    $result = [UIntPtr]::Zero
    # HWND_BROADCAST, WM_SETTINGCHANGE, SMTO_ABORTIFHUNG
    [HstCommanderInstall.Environment]::SendMessageTimeout([IntPtr]0xffff, 0x1a, [UIntPtr]::Zero, 'Environment', 2, 5000, [ref]$result) | Out-Null
    return $true
}

Install-HstCommander -InstallTui (-not $SmbOnly) -InstallSmb ($Smb -or $SmbOnly) -Tag $Version -Remove $Uninstall `
    -Terminal (-not $NoTerminal) -InstallWt $InstallTerminal
