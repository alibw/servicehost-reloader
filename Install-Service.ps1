#Requires -RunAsAdministrator
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$InstallDirectory,
    [Parameter(Mandatory)][pscredential]$Credential
)

$ErrorActionPreference = 'Stop'
$name = 'ServiceHostReloader'
if (Get-Service -Name $name -ErrorAction SilentlyContinue) {
    throw "Service '$name' is already installed."
}
$install = (Resolve-Path -LiteralPath $InstallDirectory).ProviderPath
$exe = Join-Path $install "$name.exe"
foreach ($file in @("$name.exe", "$name.dll", 'appsettings.json', 'Invoke-IisPool.ps1')) {
    if (!(Test-Path -LiteralPath (Join-Path $install $file) -PathType Leaf)) {
        throw "Missing '$file' in '$install'. Publish the project first."
    }
}
$settings = Get-Content -LiteralPath (Join-Path $install 'appsettings.json') -Raw | ConvertFrom-Json
if (!$settings.Server -or $settings.Server -eq 'iis-server.example.com') {
    throw 'Set Server in the installed appsettings.json before registering the service.'
}

$account = [System.Security.Principal.NTAccount]::new($Credential.UserName)
$sidType = [System.Security.Principal.SecurityIdentifier]
$accountSid = $account.Translate($sidType)
$data = Join-Path ([Environment]::GetFolderPath('CommonApplicationData')) $name
if (!(Test-Path -LiteralPath $data)) {
    New-Item -Path $data -ItemType Directory | Out-Null
}
if ((Get-Item -LiteralPath $data -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) {
    throw "Service data directory '$data' cannot be a junction or symbolic link."
}
$acl = Get-Acl -LiteralPath $data
$acl.SetAccessRuleProtection($true, $false)
foreach ($rule in @($acl.GetAccessRules($true, $false, $sidType))) {
    $acl.RemoveAccessRuleSpecific($rule)
}
foreach ($adminSid in @('S-1-5-18', 'S-1-5-32-544')) {
    $acl.AddAccessRule([System.Security.AccessControl.FileSystemAccessRule]::new(
        [System.Security.Principal.SecurityIdentifier]::new($adminSid), 'FullControl',
        'ContainerInherit,ObjectInherit', 'None', 'Allow'))
}
$acl.AddAccessRule([System.Security.AccessControl.FileSystemAccessRule]::new(
    $accountSid, 'Modify', 'ContainerInherit,ObjectInherit', 'None', 'Allow'))
Set-Acl -LiteralPath $data -AclObject $acl

if (![System.Diagnostics.EventLog]::SourceExists($name)) {
    New-EventLog -LogName Application -Source $name
}
$service = @{
    Name = $name
    BinaryPathName = '"' + $exe + '"'
    DisplayName = 'IIS ServiceHost Pool Reloader'
    Description = 'Monitors and optionally starts the configured remote IIS application pool.'
    StartupType = 'Automatic'
    Credential = $Credential
}
New-Service @service
