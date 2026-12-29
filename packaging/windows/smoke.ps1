$ErrorActionPreference = 'Stop'

$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
if (!([Security.Principal.WindowsPrincipal]::new($identity)).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw 'MSI smoke test requires an elevated, disposable Windows runner.'
}
$msi = Get-ChildItem artifacts/release -Filter *.msi -File
$root = Join-Path ([Environment]::GetFolderPath('ProgramFiles')) 'MARS'
$current = Join-Path $root 'current'
$state = Join-Path ([Environment]::GetFolderPath('CommonApplicationData')) 'MARS'
$shortcut = Join-Path ([Environment]::GetFolderPath('CommonPrograms')) 'MARS.lnk'

function Invoke-Msi([string]$Mode) {
    $log = Join-Path $PWD "artifacts/msi-$($Mode.TrimStart('/')).log"
    $process = Start-Process "$env:SystemRoot/System32/msiexec.exe" -ArgumentList "$Mode `"$($msi.FullName)`" /qn /norestart /l*v `"$log`"" -Wait -PassThru
    if ($process.ExitCode -ne 0) {
        Get-Content -LiteralPath $log -Tail 100 | Write-Host
        throw "msiexec $Mode failed with code $($process.ExitCode)."
    }
}

function Test-PathEntry {
    $machinePath = [Environment]::GetEnvironmentVariable('Path', 'Machine')
    @($machinePath.Split(';') | Where-Object { $_.Trim().Trim('"').TrimEnd('\') -eq $current }).Count -eq 1
}

function Assert-Protected([string]$Path) {
    $item = Get-Item -LiteralPath $Path
    $acl = Get-Acl -LiteralPath $Path
    $sid = [Security.Principal.SecurityIdentifier]
    $trusted = 'S-1-5-18', 'S-1-5-32-544', 'S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464'
    $write = [Security.AccessControl.FileSystemRights]'Write,Delete,DeleteSubdirectoriesAndFiles,ChangePermissions,TakeOwnership'
    if (($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -or $acl.GetOwner($sid).Value -notin $trusted) {
        throw "Missing protected owner or redirected path: $Path"
    }
    foreach ($rule in $acl.GetAccessRules($true, $true, $sid)) {
        if ($rule.AccessControlType -eq 'Allow' -and !($rule.PropagationFlags -band 'InheritOnly') -and
            ([int]$rule.FileSystemRights -band ([int]$write -bor 0x50000000)) -and $rule.IdentityReference.Value -notin $trusted) {
            throw "Untrusted write access to ${Path}: $($rule.IdentityReference.Value)"
        }
    }
}

if ((Test-Path $root) -or (Get-Service MarsDaemon -ErrorAction SilentlyContinue)) { throw 'Smoke test requires a fresh runner.' }
Invoke-Msi /i
try {
    (Get-Service MarsDaemon).WaitForStatus('Running', [TimeSpan]::FromSeconds(30))
    $ready = $false
    $deadline = [DateTime]::UtcNow.AddSeconds(30)
    do {
        $cli = Start-Process "$current/mars.exe" -ArgumentList '--update-status' -NoNewWindow -PassThru
        if (!$cli.WaitForExit(5000)) {
            Stop-Process -Id $cli.Id -ErrorAction SilentlyContinue
        } elseif ($cli.ExitCode -eq 0) {
            $ready = $true
            break
        }
        Start-Sleep -Seconds 1
    } while ([DateTime]::UtcNow -lt $deadline)
    if (!$ready) { throw 'Installed daemon did not respond to mars.exe --update-status.' }
    $service = Get-CimInstance Win32_Service -Filter "Name='MarsDaemon'"
    if ($service.StartName -ne 'LocalSystem' -or $service.StartMode -ne 'Auto' -or
        $service.PathName.Trim('"') -ne (Join-Path $current 'Mars.Daemon.exe')) { throw 'Unexpected service registration.' }
    foreach ($path in $root, $current, "$root/packages", "$root/Update.exe", $state) { Assert-Protected $path }
    foreach ($exe in 'mars.exe', 'ffmpeg.exe', 'ffplay.exe', 'Mars App.exe') {
        if (!(Test-Path "$current/$exe" -PathType Leaf)) { throw "Missing installed $exe" }
    }
    if (!(Test-PathEntry)) { throw 'Expected one system PATH entry pointing to MARS current.' }
    if (!(Test-Path -LiteralPath $shortcut)) { throw 'Missing all-users UI shortcut.' }
    $link = (New-Object -ComObject WScript.Shell).CreateShortcut($shortcut)
    if ($link.TargetPath -ne (Join-Path $current 'Mars App.exe')) { throw 'Shortcut does not target the UI.' }
    Set-Content -LiteralPath "$state/smoke-persistent-data.txt" -Value 'keep'
} finally {
    Invoke-Msi /x
}
if ((Get-Service MarsDaemon -ErrorAction SilentlyContinue) -or (Test-PathEntry) -or (Test-Path -LiteralPath $shortcut)) {
    throw 'MSI uninstall did not remove the service, PATH entry and shortcut.'
}
if (!(Test-Path -LiteralPath "$state/smoke-persistent-data.txt")) { throw 'MSI uninstall removed persistent state.' }
