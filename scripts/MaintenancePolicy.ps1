function Get-MaintenanceDecision($Latest, $Manifest, $State) {
    if (!$Latest.assemblyVersion -or !$Latest.supportedGameVer -or !$Latest.runtimeVersion) {
        throw 'Stable Dalamud metadata is incomplete.'
    }
    if ($Latest.isApplicableForCurrentGameVer -ne $true) { return 'waiting-for-dalamud' }
    if ([version]$Latest.assemblyVersion -lt [version]$State.dalamudVersion) { return 'rollback' }
    $apiMajor = ([version]$Latest.assemblyVersion).Major
    $stateRuntime = if ($State.PSObject.Properties['runtimeVersion']) { $State.runtimeVersion } else { $null }
    if ($Latest.assemblyVersion -eq $State.dalamudVersion -and
        $Latest.supportedGameVer -eq $State.gameVersion -and
        $Latest.supportedGameVer -eq $Manifest.ApplicableVersion -and
        $apiMajor -eq $Manifest.DalamudApiLevel -and
        (!$stateRuntime -or $Latest.runtimeVersion -eq $stateRuntime)) {
        return 'unchanged'
    }
    return 'rebuild'
}

function Get-MaintenanceWork($Latest, $Manifest, $State, $Feed, [switch]$ForceCheck) {
    $decision = Get-MaintenanceDecision $Latest $Manifest $State
    $pending = [version]$Manifest.AssemblyVersion -gt [version]$Feed.AssemblyVersion
    $dotnetMajor = ([version]$Latest.runtimeVersion).Major
    [pscustomobject]@{
        Decision = $decision
        Needed = [bool]($ForceCheck -or $pending -or ($decision -notin @('unchanged', 'waiting-for-dalamud')))
        BuildCandidate = [bool]($decision -in @('unchanged', 'rebuild'))
        DotnetMajor = $dotnetMajor
    }
}
