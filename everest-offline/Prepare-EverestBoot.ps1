[CmdletBinding()]
param([string]$Root='C:\CelesteTV', [string]$OutputName='everest-boot-v2')
$ErrorActionPreference='Stop'
$Root=(Resolve-Path -LiteralPath $Root).Path
$src=Join-Path $Root 'work4\everest-offline-1.6458.0'
if ($OutputName -notmatch '^everest-boot-v[0-9]+
$dotnet=Join-Path $Root 'toolchain\dotnet\dotnet.exe'
$cecil=Join-Path $src 'Mono.Cecil.dll'
$project=Join-Path $PSScriptRoot 'BootPatcher.csproj'
foreach ($p in @($dotnet,$cecil,$project)) {
    if (!(Test-Path -LiteralPath $p -PathType Leaf)) { throw "Missing $p" }
}
& $dotnet run --project $project -c Release "-p:CecilPath=$cecil" -- $src $dst
if ($LASTEXITCODE -ne 0) { throw 'Boot patch failed; do not package' }
Write-Host "Prepared: $dst"
) { throw 'Invalid output directory name' }
$dst=Join-Path (Join-Path $Root 'work4') $OutputName
$dotnet=Join-Path $Root 'toolchain\dotnet\dotnet.exe'
$cecil=Join-Path $src 'Mono.Cecil.dll'
$project=Join-Path $PSScriptRoot 'BootPatcher.csproj'
foreach ($p in @($dotnet,$cecil,$project)) {
    if (!(Test-Path -LiteralPath $p -PathType Leaf)) { throw "Missing $p" }
}
& $dotnet run --project $project -c Release "-p:CecilPath=$cecil" -- $src $dst
if ($LASTEXITCODE -ne 0) { throw 'Boot patch failed; do not package' }
Write-Host "Prepared: $dst"
