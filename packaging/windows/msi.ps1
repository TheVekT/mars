param([Parameter(Mandatory)][string]$Path)
$ErrorActionPreference = 'Stop'

function Invoke-Com($Object, $Member, [object[]]$Arguments = @(), $Access = 'InvokeMethod') {
    $Object.GetType().InvokeMember($Member, $Access, $null, $Object, $Arguments)
}

function Invoke-Sql([string]$Sql, [int]$Columns = 0) {
    $view = Invoke-Com $db OpenView @($Sql)
    try {
        $null = Invoke-Com $view Execute
        if ($Columns) {
            while ($record = Invoke-Com $view Fetch) {
                try {
                    $row = @(for ($i = 1; $i -le $Columns; $i++) { Invoke-Com $record StringData @($i) GetProperty })
                    ,$row
                } finally { $null = [Runtime.InteropServices.Marshal]::ReleaseComObject($record) }
            }
        }
    } catch {
        throw "MSI SQL failed: $Sql`n$_"
    } finally {
        $null = Invoke-Com $view Close
        $null = [Runtime.InteropServices.Marshal]::ReleaseComObject($view)
    }
}

function Find-File([string]$Name) {
    $match = @(Invoke-Sql 'SELECT `File`.`File`, `File`.`FileName`, `Component`.`Component`, `Component`.`Directory_`, `Component`.`KeyPath` FROM `File`, `Component` WHERE `File`.`Component_` = `Component`.`Component`' 5 |
        Where-Object { ($_[1] -split '\|')[-1] -ceq $Name })
    if ($match.Count -ne 1 -or $match[0][0] -cne $match[0][4]) { throw "Expected a unique MSI component keyed by $Name" }
    return @{ File = $match[0][0]; Component = $match[0][2]; Directory = $match[0][3] }
}

$installer = New-Object -ComObject WindowsInstaller.Installer
$db = Invoke-Com $installer OpenDatabase @((Resolve-Path -LiteralPath $Path).Path, 1)
try {
    $daemon = Find-File 'Mars.Daemon.exe'
    $ui = Find-File 'Mars App.exe'
    if ($daemon.Directory -cne $ui.Directory) { throw 'The daemon and UI must be in the same installed directory.' }
    $directory = $daemon.Directory
    $location = @(Invoke-Sql ('SELECT `Directory_Parent`, `DefaultDir` FROM `Directory` WHERE `Directory` = ''{0}''' -f $directory) 2)
    if ($location.Count -ne 1 -or $location[0][0] -cne 'INSTALLFOLDER' -or ($location[0][1] -split '\|')[-1] -cne 'current') {
        throw 'Unexpected Velopack MSI directory layout.'
    }
    $scope = @(Invoke-Sql 'SELECT `Value` FROM `Property` WHERE `Property` = ''ALLUSERS''' 1)
    if ($scope.Count -ne 1 -or $scope[0][0] -ne '1') { throw 'Velopack MSI is not PerMachine.' }

    # Native MSI actions control the service lifecycle; updater .nupkgs still use Velopack hooks.
    foreach ($action in 'SetInstallHookData', 'InstallHookDeferred', 'SetUninstallHookData', 'UninstallHookDeferred') {
        Invoke-Sql ('DELETE FROM `InstallExecuteSequence` WHERE `Action` = ''{0}''' -f $action)
    }
    Invoke-Sql 'DELETE FROM `ControlEvent` WHERE `Event` = ''DoAction'' AND `Argument` = ''RustLaunchApplication'''
    $setters = @(Invoke-Sql 'SELECT `Action` FROM `CustomAction` WHERE `Type` = 51 AND `Source` = ''INSTALLFOLDER''' 1)
    foreach ($setter in $setters) {
        Invoke-Sql ('DELETE FROM `InstallExecuteSequence` WHERE `Action` = ''{0}''' -f $setter[0])
    }
    # No alternate destination: basic UI and an execution-sequence setter also apply to silent installs.
    if (@(Invoke-Sql 'SELECT `Property` FROM `Property` WHERE `Property` = ''LIMITUI''' 1).Count) {
        Invoke-Sql 'UPDATE `Property` SET `Value` = ''1'' WHERE `Property` = ''LIMITUI'''
    } else {
        Invoke-Sql 'INSERT INTO `Property` (`Property`, `Value`) VALUES (''LIMITUI'', ''1'')'
    }
    Invoke-Sql 'DELETE FROM `Property` WHERE `Property` = ''VELOPACK_INSTALLDIR'''
    Invoke-Sql 'INSERT INTO `CustomAction` (`Action`, `Type`, `Source`, `Target`) VALUES (''MarsFixedInstallFolder'', 51, ''INSTALLFOLDER'', ''[ProgramFiles64Folder]MARS'')'
    Invoke-Sql 'INSERT INTO `InstallExecuteSequence` (`Action`, `Sequence`) VALUES (''MarsFixedInstallFolder'', 999)'

    Invoke-Sql @'
CREATE TABLE `ServiceInstall` (`ServiceInstall` CHAR(72) NOT NULL, `Name` CHAR(255) NOT NULL, `DisplayName` CHAR(255) LOCALIZABLE, `ServiceType` LONG NOT NULL, `StartType` LONG NOT NULL, `ErrorControl` LONG NOT NULL, `LoadOrderGroup` CHAR(255), `Dependencies` CHAR(255), `StartName` CHAR(255), `Password` CHAR(255), `Arguments` CHAR(255), `Component_` CHAR(72) NOT NULL, `Description` CHAR(255) LOCALIZABLE PRIMARY KEY `ServiceInstall`)
'@
    Invoke-Sql @'
CREATE TABLE `ServiceControl` (`ServiceControl` CHAR(72) NOT NULL, `Name` CHAR(255) NOT NULL, `Event` SHORT NOT NULL, `Arguments` CHAR(255) LOCALIZABLE, `Wait` SHORT, `Component_` CHAR(72) NOT NULL PRIMARY KEY `ServiceControl`)
'@
    Invoke-Sql @'
CREATE TABLE `Environment` (`Environment` CHAR(72) NOT NULL, `Name` CHAR(255) NOT NULL LOCALIZABLE, `Value` CHAR(255) LOCALIZABLE, `Component_` CHAR(72) NOT NULL PRIMARY KEY `Environment`)
'@
    Invoke-Sql @'
CREATE TABLE `Shortcut` (`Shortcut` CHAR(72) NOT NULL, `Directory_` CHAR(72) NOT NULL, `Name` CHAR(128) NOT NULL LOCALIZABLE, `Component_` CHAR(72) NOT NULL, `Target` CHAR(72) NOT NULL, `Arguments` CHAR(255), `Description` CHAR(255) LOCALIZABLE, `Hotkey` SHORT, `Icon_` CHAR(72), `IconIndex` SHORT, `ShowCmd` SHORT, `WkDir` CHAR(72), `DisplayResourceDLL` CHAR(255), `DisplayResourceId` SHORT, `DescriptionResourceDLL` CHAR(255), `DescriptionResourceId` SHORT PRIMARY KEY `Shortcut`)
'@
    Invoke-Sql ('INSERT INTO `ServiceInstall` (`ServiceInstall`, `Name`, `DisplayName`, `ServiceType`, `StartType`, `ErrorControl`, `Component_`) VALUES (''MarsService'', ''MarsDaemon'', ''MARS Background Daemon'', 16, 2, 32769, ''{0}'')' -f $daemon.Component)
    Invoke-Sql ('INSERT INTO `ServiceControl` (`ServiceControl`, `Name`, `Event`, `Wait`, `Component_`) VALUES (''MarsService'', ''MarsDaemon'', 163, 1, ''{0}'')' -f $daemon.Component)
    Invoke-Sql ('INSERT INTO `Environment` (`Environment`, `Name`, `Value`, `Component_`) VALUES (''MarsPath'', ''=-*Path'', ''[{0}];[~]'', ''{1}'')' -f $directory, $daemon.Component)
    Invoke-Sql 'INSERT INTO `Directory` (`Directory`, `Directory_Parent`, `DefaultDir`) VALUES (''ProgramMenuFolder'', ''TARGETDIR'', ''.'')'
    Invoke-Sql ('INSERT INTO `Shortcut` (`Shortcut`, `Directory_`, `Name`, `Component_`, `Target`, `WkDir`) VALUES (''MarsUi'', ''ProgramMenuFolder'', ''MARS'', ''{0}'', ''[#{1}]'', ''{2}'')' -f $ui.Component, $ui.File, $directory)

    foreach ($entry in @{
        StopServices = 1900; DeleteServices = 2000; RemoveShortcuts = 3200; RemoveEnvironmentStrings = 3300
        CreateShortcuts = 4500; WriteEnvironmentStrings = 5200; InstallServices = 5800; StartServices = 5900
    }.GetEnumerator()) {
        Invoke-Sql ('INSERT INTO `InstallExecuteSequence` (`Action`, `Sequence`) VALUES (''{0}'', {1})' -f $entry.Key, $entry.Value)
    }
    $null = Invoke-Com $db Commit
} finally {
    $null = [Runtime.InteropServices.Marshal]::ReleaseComObject($db)
    $null = [Runtime.InteropServices.Marshal]::ReleaseComObject($installer)
}
