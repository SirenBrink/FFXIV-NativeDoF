$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/MaintenancePolicy.ps1"
$manifest = [pscustomobject]@{ ApplicableVersion='2026.10.16.0000.0000'; DalamudApiLevel=15 }
$state = [pscustomobject]@{ gameVersion=$manifest.ApplicableVersion; dalamudVersion='15.0.3.9' }
$latest = [pscustomobject]@{ supportedGameVer=$manifest.ApplicableVersion; assemblyVersion='15.0.3.9'; runtimeVersion='10.0.0'; isApplicableForCurrentGameVer=$true }
function Check($Expected) {
    if ((Get-MaintenanceDecision $latest $manifest $state) -ne $Expected) { throw "Expected $Expected" }
}
Check 'unchanged'
$latest.assemblyVersion='15.0.3.10'; Check 'rebuild'
$latest.isApplicableForCurrentGameVer=$false; Check 'game-patch'
$latest.isApplicableForCurrentGameVer=$true
$latest.supportedGameVer='2026.11.01.0000.0000'; Check 'game-patch'
$latest.supportedGameVer=$manifest.ApplicableVersion
$latest.assemblyVersion='16.0.0.0'; Check 'api-change'
$latest.assemblyVersion='15.0.3.8'; Check 'rollback'
$latest.assemblyVersion='15.0.3.10'; $latest.runtimeVersion='11.0.0'; Check 'api-change'
$latest.runtimeVersion=$null
$rejected=$false
try { Get-MaintenanceDecision $latest $manifest $state | Out-Null } catch { $rejected=$true }
if (!$rejected) { throw 'Incomplete metadata was accepted' }
Write-Output 'PASS: 8 maintenance decision checks'
$latest.runtimeVersion='10.0.0'; $latest.assemblyVersion='15.0.3.9'
$manifest | Add-Member AssemblyVersion '0.1.8.0'
$feed = [pscustomobject]@{ AssemblyVersion='0.1.8.0' }
if ((Get-MaintenanceWork $latest $manifest $state $feed).Needed) { throw 'Unchanged releases should skip maintenance' }
if (!(Get-MaintenanceWork $latest $manifest $state $feed -ForceCheck).Needed) { throw 'Manual checks should run' }
$latest.assemblyVersion='15.0.3.10'
$result=Get-MaintenanceWork $latest $manifest $state $feed
if (!$result.Needed -or !$result.BuildCandidate) { throw 'New compatible revision should build' }
$latest.assemblyVersion='15.0.3.9'; $feed.AssemblyVersion='0.1.7.0'
if (!(Get-MaintenanceWork $latest $manifest $state $feed).Needed) { throw 'Incomplete feed publication should resume' }
$latest.supportedGameVer='2026.11.01.0000.0000'
$result=Get-MaintenanceWork $latest $manifest $state $feed
if (!$result.Needed -or $result.BuildCandidate) { throw 'Game updates should be reported without preparing a build' }
Write-Output 'PASS: 5 release detection checks'

& {
    Set-StrictMode -Version Latest
    $tokens = $null; $errors = $null
    $ast = [System.Management.Automation.Language.Parser]::ParseFile("$PSScriptRoot/Maintain.ps1", [ref]$tokens, [ref]$errors)
    if ($errors.Count -gt 0) { throw "Maintain.ps1 parse errors: $($errors -join '; ')" }
    foreach ($fn in $ast.FindAll({ $args[0] -is [System.Management.Automation.Language.FunctionDefinitionAst] }, $false)) {
        if ($fn.Name -in @('Summary','GitHub','Blocked')) { Invoke-Expression $fn.Extent.Text }
    }
    $ValidateOnly = $false
    $prevRepo = $env:GITHUB_REPOSITORY; $prevToken = $env:GH_TOKEN; $prevSummary = $env:GITHUB_STEP_SUMMARY
    try {
        $env:GITHUB_REPOSITORY = 'SirenBrink/FFXIV-NativeDoF'
        $env:GH_TOKEN = 'test-token'
        $env:GITHUB_STEP_SUMMARY = $null
        $calls = [System.Collections.Generic.List[object]]::new()
        function Invoke-RestMethod {
            [CmdletBinding()]
            param($Uri, $Method, $Headers, $ContentType, $Body)
            $calls.Add([pscustomobject]@{ Uri=$Uri; Method=$Method; Body=$Body })
            if ($Method -eq 'Get') { $PSCmdlet.WriteObject([object[]]@(), $false) } else { [pscustomobject]@{ number=1 } }
        }
        Blocked 'Test game-patch reason' | Out-Null
        if ($calls.Count -ne 2 -or $calls[0].Method -ne 'Get' -or $calls[1].Method -ne 'Post') {
            throw 'Blocked should open an issue when the open-issues response is an empty array'
        }
    } finally {
        $env:GITHUB_REPOSITORY = $prevRepo; $env:GH_TOKEN = $prevToken; $env:GITHUB_STEP_SUMMARY = $prevSummary
    }
}
Write-Output 'PASS: 1 strict-mode empty GitHub API array check'
