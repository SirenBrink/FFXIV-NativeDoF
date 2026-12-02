param(
    [Parameter(Mandatory=$true)][string]$DalamudLibPath,
    [string]$Dotnet = 'dotnet',
    [int]$RuntimeMajor = 0
)
$ErrorActionPreference = 'Stop'
$DalamudLibPath = (Resolve-Path -LiteralPath $DalamudLibPath).Path
foreach ($library in @('Dalamud.dll','Dalamud.Bindings.ImGui.dll','FFXIVClientStructs.dll')) {
    if (-not (Test-Path -LiteralPath (Join-Path $DalamudLibPath $library))) { throw "Missing reference: $library" }
}
if ($RuntimeMajor -le 0) {
    $csprojText = Get-Content -LiteralPath "$PSScriptRoot\src\NativeDof.csproj" -Raw
    if ($csprojText -match '<TargetFramework>net(\d+)\.0-windows</TargetFramework>') {
        $RuntimeMajor = [int]$Matches[1]
    } else {
        $RuntimeMajor = 10
    }
}
$pluginTfm = "net$RuntimeMajor.0-windows"
$testTfm = "net$RuntimeMajor.0"
$env:DOTNET_CLI_HOME = "$PSScriptRoot\.build\dotnet-home"
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_GENERATE_ASPNET_CERTIFICATE = 'false'
& $Dotnet build "$PSScriptRoot\src\NativeDof.csproj" -c Release "-p:TargetFramework=$pluginTfm" "-p:DalamudLibPath=$DalamudLibPath" --configfile "$PSScriptRoot\NuGet.Config"
if ($LASTEXITCODE -ne 0) { throw 'Plugin build failed' }
& $Dotnet restore "$PSScriptRoot\tests\NativeDof.Tests.csproj" "-p:TargetFramework=$testTfm" "-p:DalamudLibPath=$DalamudLibPath" --configfile "$PSScriptRoot\NuGet.Config"
if ($LASTEXITCODE -ne 0) { throw 'Test restore failed' }
& $Dotnet run --project "$PSScriptRoot\tests\NativeDof.Tests.csproj" -c Release --no-restore "-p:TargetFramework=$testTfm" "-p:DalamudLibPath=$DalamudLibPath"
if ($LASTEXITCODE -ne 0) { throw 'Tests failed' }
$release = "$PSScriptRoot\release\NativeDof"
New-Item -ItemType Directory -Path $release -Force | Out-Null
foreach ($name in @('NativeDof.dll','NativeDof.json','NativeDof.deps.json')) {
    Copy-Item -LiteralPath "$PSScriptRoot\src\bin\Release\$pluginTfm\$name" -Destination $release -Force
}
Copy-Item -LiteralPath "$PSScriptRoot\README.md" -Destination $release -Force
$manifest = Get-Content -LiteralPath "$release\NativeDof.json" -Raw | ConvertFrom-Json
$assemblyVersion = [Reflection.AssemblyName]::GetAssemblyName("$release\NativeDof.dll").Version
if ($assemblyVersion.ToString() -ne $manifest.AssemblyVersion) { throw 'DLL and manifest versions differ' }
$packageVersion = $assemblyVersion.ToString(3)
Compress-Archive -Path "$release\*" -DestinationPath "$PSScriptRoot\release\NativeDof-$packageVersion.zip" -Force
Write-Output "Built and tested: $release\NativeDof.dll ($pluginTfm)"
