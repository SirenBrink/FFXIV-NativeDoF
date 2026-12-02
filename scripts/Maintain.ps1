param(
    [switch]$ValidateOnly,
    [string]$Dotnet = 'dotnet'
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
. "$PSScriptRoot/MaintenancePolicy.ps1"
Set-Location (Split-Path $PSScriptRoot -Parent)

$IssueTitle = 'Native DoF compatibility maintenance needs attention'

function Summary([string]$Text) {
    Write-Output $Text
    if ($env:GITHUB_STEP_SUMMARY) { Add-Content -LiteralPath $env:GITHUB_STEP_SUMMARY -Value $Text }
}
function GitHub([string]$Path, [string]$Method='Get', $Body=$null) {
    $parameters = @{ Uri="https://api.github.com/repos/$env:GITHUB_REPOSITORY/$Path"; Method=$Method; Headers=@{
        Authorization="Bearer $env:GH_TOKEN"; Accept='application/vnd.github+json'; 'X-GitHub-Api-Version'='2022-11-28' } }
    if ($null -ne $Body) { $parameters.ContentType='application/json'; $parameters.Body=ConvertTo-Json $Body -Depth 10 }
    $result = Invoke-RestMethod @parameters
    if ($result -is [Array]) {
        foreach ($item in $result) { $item }
    } elseif ($null -ne $result) {
        $result
    }
}
function FindMaintenanceIssue() {
    $issues = @(GitHub 'issues?state=open&per_page=100')
    $issues | Where-Object { -not $_.PSObject.Properties['pull_request'] -and $_.title -eq $IssueTitle } | Select-Object -First 1
}
function Blocked([string]$Reason) {
    Summary $Reason
    if ($ValidateOnly) { throw $Reason }
    $body = "Automated maintenance cannot publish an update.`n`n$Reason`n`nThe existing release and plugin feed are retained. Review native compatibility or resolve the build failure, then run the workflow again."
    $issue = FindMaintenanceIssue
    if ($issue) {
        if ($issue.body -ne $body) { GitHub "issues/$($issue.number)" Patch @{body=$body} | Out-Null }
    } else { GitHub 'issues' Post @{title=$IssueTitle;body=$body} | Out-Null }
}
function CloseMaintenanceIssue([string]$Comment) {
    $issue = FindMaintenanceIssue
    if ($issue) {
        GitHub "issues/$($issue.number)/comments" Post @{body=$Comment} | Out-Null
        GitHub "issues/$($issue.number)" Patch @{state='closed'} | Out-Null
    }
}
function CheckedGit([string[]]$Arguments) {
    & git @Arguments
    if ($LASTEXITCODE -ne 0) { throw "Git operation failed: $($Arguments[0])" }
}
function SaveJson($Value, [string]$Path) { ConvertTo-Json -InputObject $Value -Depth 10 | Set-Content -LiteralPath $Path -Encoding utf8 }
function SetTargetFramework([string]$Path, [string]$Framework) {
    $full = Join-Path $PWD $Path
    $content = [IO.File]::ReadAllText($full) -replace '<TargetFramework>[^<]+</TargetFramework>', "<TargetFramework>$Framework</TargetFramework>"
    [IO.File]::WriteAllText($full, $content)
}
function AssertPackage([string]$Path, [string]$Version) {
    $archive=[IO.Compression.ZipFile]::OpenRead((Resolve-Path $Path))
    try {
        foreach($name in @('NativeDof.dll','NativeDof.json','NativeDof.deps.json')) {
            $entry=$archive.GetEntry($name)
            if (!$entry) { throw "Missing packaged file: $name" }
            $stream=$entry.Open()
            try { $hash=[Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($stream)) } finally { $stream.Dispose() }
            if ($hash -ne (Get-FileHash "release/NativeDof/$name").Hash) { throw "Published file differs: $name" }
        }
    } finally { $archive.Dispose() }
    $manifest=Get-Content release/NativeDof/NativeDof.json -Raw | ConvertFrom-Json
    if ($manifest.AssemblyVersion -ne "$Version.0") { throw 'Package version mismatch' }
}

try {
    if (!$ValidateOnly -and ($env:GITHUB_ACTIONS -ne 'true' -or $env:GITHUB_REF -ne 'refs/heads/main')) {
        throw 'Publishing is only allowed in the main-branch GitHub Actions workflow. Use -ValidateOnly locally.'
    }
    $latest=Invoke-RestMethod 'https://kamori.goats.dev/Dalamud/Release/VersionInfo'
    $manifest=Get-Content src/NativeDof.json -Raw | ConvertFrom-Json
    $state=Get-Content maintenance.json -Raw | ConvertFrom-Json
    $feed=@(Get-Content repo.json -Raw | ConvertFrom-Json)
    $decision=Get-MaintenanceDecision $latest $manifest $state
    if ($decision -eq 'waiting-for-dalamud') {
        Summary "Waiting for stable Dalamud to support the current game version (Dalamud $($latest.assemblyVersion), game $($latest.supportedGameVer)). No changes made."
        exit 0
    }
    if ($decision -eq 'rollback') {
        Blocked "Reason: rollback. Stable Dalamud $($latest.assemblyVersion) is older than last processed $($state.dalamudVersion)."
        exit 0
    }
    $pending=[version]$manifest.AssemblyVersion -gt [version]$feed[0].AssemblyVersion
    if ($decision -eq 'unchanged' -and !$pending -and !$ValidateOnly) { Summary 'No compatibility changes; no release needed.'; exit 0 }
    if ($pending -and $decision -ne 'unchanged') { throw 'An unfinished release exists alongside a newer Dalamud revision. Reconcile it before publishing.' }
    $download=[uri]$latest.downloadUrl
    if ($download.Scheme -ne 'https' -or $download.Host -ne 'kamori.goats.dev' -or !$download.AbsolutePath.StartsWith('/File/Get/')) {
        throw 'Unexpected Dalamud download URL'
    }
    New-Item -ItemType Directory -Path '.build/maintenance' -Force | Out-Null
    Invoke-WebRequest $download.AbsoluteUri -OutFile '.build/maintenance/dalamud.zip'
    Expand-Archive '.build/maintenance/dalamud.zip' '.build/maintenance/dalamud' -Force
    $dlls=@(Get-ChildItem '.build/maintenance/dalamud' -Filter Dalamud.dll -Recurse)
    if ($dlls.Count -ne 1) { throw 'Cannot identify downloaded Dalamud reference directory' }
    $references=$dlls[0].DirectoryName
    $actual=[Reflection.AssemblyName]::GetAssemblyName($dlls[0].FullName).Version.ToString()
    if ($actual -ne $latest.assemblyVersion) { throw 'Downloaded Dalamud version differs from metadata' }

    $runtimeMajor=([version]$latest.runtimeVersion).Major
    $apiMajor=([version]$latest.assemblyVersion).Major
    $netTfm="net$runtimeMajor.0"
    $winTfm="net$runtimeMajor.0-windows"

    & $Dotnet restore scripts/VerifyLayouts/VerifyLayouts.csproj "-p:TargetFramework=$netTfm" --configfile NuGet.Config
    if ($LASTEXITCODE -ne 0) {
        Blocked "Layout verifier restore failed against .NET $runtimeMajor (Dalamud $actual, game $($latest.supportedGameVer))."
        exit 0
    }
    & $Dotnet run --project scripts/VerifyLayouts/VerifyLayouts.csproj -c Release --no-restore "-p:TargetFramework=$netTfm" -- "$references/FFXIVClientStructs.dll"
    if ($LASTEXITCODE -ne 0) {
        Blocked "Required FFXIVClientStructs types or fields are missing in Dalamud $actual (game $($latest.supportedGameVer))."
        exit 0
    }

    $version=([version]$manifest.AssemblyVersion).ToString(3)
    if (!$ValidateOnly -and !$pending) {
        $allReleases=@()
        for ($page=1; ; $page++) {
            $batch=@(GitHub "releases?per_page=100&page=$page")
            $allReleases += $batch
            if ($batch.Count -lt 100) { break }
        }
        $highest=[version]$manifest.AssemblyVersion
        foreach($release in $allReleases) {
            $parsed=$null
            if ([version]::TryParse(($release.tag_name -replace '^v',''), [ref]$parsed) -and $parsed -gt $highest) { $highest=$parsed }
        }
        if ([version]$feed[0].AssemblyVersion -gt $highest) { $highest=[version]$feed[0].AssemblyVersion }
        $version="$($highest.Major).$($highest.Minor).$($highest.Build + 1)"
        $oldVersion=([version]$manifest.AssemblyVersion).ToString(3)
        $projectPath=Join-Path $PWD 'src/NativeDof.csproj'
        $project=[IO.File]::ReadAllText($projectPath) -replace '<Version>[^<]+</Version>',"<Version>$version</Version>"
        [IO.File]::WriteAllText($projectPath,$project)
        SetTargetFramework 'src/NativeDof.csproj' $winTfm
        SetTargetFramework 'tests/NativeDof.Tests.csproj' $netTfm
        SetTargetFramework 'scripts/VerifyLayouts/VerifyLayouts.csproj' $netTfm
        foreach($path in @('src/Plugin.cs','src/NativeBackend.cs')) {
            $full=Join-Path $PWD $path
            [IO.File]::WriteAllText($full,[IO.File]::ReadAllText($full).Replace("Native DoF Prototype $oldVersion","Native DoF Prototype $version").Replace("Native DoF $oldVersion`:","Native DoF $version`:"))
        }
        $manifest.AssemblyVersion="$version.0"
        $manifest.ApplicableVersion=$latest.supportedGameVer
        $manifest.DalamudApiLevel=$apiMajor
        SaveJson $manifest 'src/NativeDof.json'
        $stateObj=[ordered]@{
            dalamudVersion=$latest.assemblyVersion
            gameVersion=$latest.supportedGameVer
            runtimeVersion=$latest.runtimeVersion
        }
        SaveJson $stateObj 'maintenance.json'
        $readme=[IO.File]::ReadAllText((Join-Path $PWD 'README.md'))
        $readme=$readme -replace 'Version \*\*\d+\.\d+\.\d+\*\*,',"Version **$version**,"
        $readme=$readme -replace 'Built against Dalamud [\d.]+ and',"Built against Dalamud $($latest.assemblyVersion) and"
        $readme=$readme -replace '`v[\d.]+` release''s `NativeDof-[\d.]+\.zip`', ('`v'+$version+'` release''s `NativeDof-'+$version+'.zip`')
        [IO.File]::WriteAllText((Join-Path $PWD 'README.md'),$readme)
    }
    & ./build.ps1 -DalamudLibPath $references -Dotnet $Dotnet -RuntimeMajor $runtimeMajor
    if ($LASTEXITCODE -ne 0) {
        Blocked "Build or regression tests failed against Dalamud $actual (API $apiMajor, .NET $($latest.runtimeVersion), game $($latest.supportedGameVer))."
        exit 0
    }
    $package="release/NativeDof-$version.zip"
    AssertPackage $package $version
    if ($ValidateOnly) { Summary "Validation passed against stable Dalamud $actual (API $apiMajor, .NET $($latest.runtimeVersion), game $($latest.supportedGameVer)). No release, repository or issue changes made."; exit 0 }

    # Stop on concurrent source changes; never rebase and publish a package built from different code.
    CheckedGit @('fetch','origin','main')
    if ((git rev-parse HEAD) -ne (git rev-parse origin/main)) { throw 'Remote main changed during this run; rerun maintenance.' }
    CheckedGit @('config','user.name','github-actions[bot]')
    CheckedGit @('config','user.email','41898282+github-actions[bot]@users.noreply.github.com')
    if (!$pending) {
        CheckedGit @('add','--','src/NativeDof.csproj','tests/NativeDof.Tests.csproj','scripts/VerifyLayouts/VerifyLayouts.csproj','src/NativeDof.json','src/Plugin.cs','src/NativeBackend.cs','maintenance.json','README.md')
        CheckedGit @('commit','-m',"Build Native DoF $version against Dalamud $actual (game $($latest.supportedGameVer), .NET $runtimeMajor)")
        CheckedGit @('push','origin','HEAD:main')
    }
    $tag="v$version"
    $sha=(git rev-parse HEAD).Trim()
    $releases=@(GitHub 'releases?per_page=100')
    $release=$releases | Where-Object tag_name -eq $tag | Select-Object -First 1
    if (!$release) {
        $notes="Rebuilt against stable Dalamud $actual (API $apiMajor, .NET $($latest.runtimeVersion)) for game build $($manifest.ApplicableVersion).`n`nFFXIVClientStructs API verification, release build, and regression tests passed. Update through /xlplugins using the existing custom repository URL."
        $release=GitHub 'releases' Post @{tag_name=$tag;target_commitish=$sha;name="Native DoF $version";body=$notes;draft=$true;prerelease=$true}
    }
    $asset=$release.assets | Where-Object name -eq "NativeDof-$version.zip" | Select-Object -First 1
    if (!$asset) {
        if (!$release.draft) { throw 'Published release has no matching asset; refusing to modify it' }
        $upload=($release.upload_url -replace '\{.*\}$','')+"?name=NativeDof-$version.zip"
        $asset=Invoke-RestMethod -Method Post -Uri $upload -Headers @{Authorization="Bearer $env:GH_TOKEN"} -ContentType 'application/zip' -InFile $package
        if ($asset.state -ne 'uploaded') { throw 'Release asset upload incomplete' }
    }
    if ($release.draft) { GitHub "releases/$($release.id)" Patch @{draft=$false} | Out-Null }
    $url="https://github.com/$env:GITHUB_REPOSITORY/releases/download/$tag/NativeDof-$version.zip"
    Invoke-WebRequest $url -OutFile '.build/maintenance/published.zip'
    AssertPackage '.build/maintenance/published.zip' $version
    foreach($prop in $manifest.PSObject.Properties) { $feed[0].($prop.Name)=$prop.Value }
    foreach($key in @('DownloadLinkInstall','DownloadLinkUpdate','DownloadLinkTesting')) { $feed[0].$key=$url }
    $feed[0].LastUpdate=[DateTimeOffset]::UtcNow.ToUnixTimeSeconds()
    SaveJson $feed 'repo.json'
    CheckedGit @('add','--','repo.json')
    CheckedGit @('commit','-m',"Publish Native DoF $version to plugin feed")
    CheckedGit @('push','origin','HEAD:main')
    $publishedFeed=Invoke-RestMethod "https://raw.githubusercontent.com/$env:GITHUB_REPOSITORY/$((git rev-parse HEAD).Trim())/repo.json"
    if ($publishedFeed[0].AssemblyVersion -ne $manifest.AssemblyVersion) { throw 'Published feed verification failed' }
    CloseMaintenanceIssue "Resolved by automated release [Native DoF $version](https://github.com/$env:GITHUB_REPOSITORY/releases/tag/$tag) (Dalamud $actual, API $apiMajor, .NET $($latest.runtimeVersion), game $($manifest.ApplicableVersion))."
    Summary "Published [Native DoF $version](https://github.com/$env:GITHUB_REPOSITORY/releases/tag/$tag) and updated the plugin feed."
} catch {
    if (!$ValidateOnly -and $env:GITHUB_ACTIONS -eq 'true') {
        try { Blocked "Maintenance failed: $($_.Exception.Message) See the workflow logs for details. If source or a release was already pushed, rerun to complete the feed update." } catch { Write-Warning 'Could not open the maintenance issue.' }
    }
    throw
}
