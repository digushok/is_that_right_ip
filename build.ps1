param(
    [Parameter(Mandatory = $true)]
    [ValidatePattern('\A[0-9]+\.[0-9]+\.[0-9]+\z')]
    [string]$Version,
    [Parameter(Mandatory = $true)]
    [ValidatePattern('\A[A-Za-z0-9-]+/[A-Za-z0-9_.-]+\z')]
    [string]$Repository,
    [string]$OutputDirectory = (Join-Path $PSScriptRoot 'dist')
)

$ErrorActionPreference = 'Stop'
$framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$compiler = Join-Path $framework 'csc.exe'
$icon = Join-Path $PSScriptRoot 'IpLaunch.ico'
$output = New-Item -ItemType Directory -Path $OutputDirectory -Force
$generated = Join-Path $output.FullName 'BuildInfo.cs'
$binary = Join-Path $output.FullName 'IpLaunch.exe'
$source = @('IpLaunch.cs', 'AppPicker.cs', 'WindowsIntegration.cs', 'LauncherUpdate.cs') |
    ForEach-Object { Join-Path $PSScriptRoot $_ }
@"
using System.Reflection;
[assembly: AssemblyProduct("IpLaunch")]
[assembly: AssemblyFileVersion("$Version.0")]
[assembly: AssemblyVersion("$Version.0")]
internal static class BuildInfo
{
    internal const string Version = "$Version";
    internal const string Repository = "$Repository";
}
"@ | Set-Content -LiteralPath $generated -Encoding UTF8
try {
    & $compiler '/nologo' '/target:winexe' '/platform:anycpu' '/codepage:65001' '/optimize+' `
        '/reference:System.Web.Extensions.dll' "/win32icon:$icon" "/resource:$icon,IpLaunch.ico" `
        "/out:$binary" $source $generated
    if ($LASTEXITCODE -ne 0) {
        throw "Compilation failed with exit code $LASTEXITCODE."
    }
}
finally {
    Remove-Item -LiteralPath $generated
}
