param(
    [string]$OutputPath = (Join-Path $PSScriptRoot 'validation/build'),
    [string]$QaRelayEndpoint,
    [string]$QaDefaultRoomCode,
    [switch]$DalamudInstall
)
$ErrorActionPreference = 'Stop'
$entry = if ($DalamudInstall) { 'TimelineRecorder' } else { 'AAA' }
$alternateEntry = if ($DalamudInstall) { 'AAA' } else { 'TimelineRecorder' }
$rootDll = (!$DalamudInstall).ToString().ToLowerInvariant()
$entryPath = Join-Path $OutputPath "$entry.dll"
if (Test-Path -LiteralPath (Join-Path $OutputPath "$alternateEntry.dll")) {
    throw 'Use separate output directories for the repository installer and manual builds.'
}
$qaRelay = $null
if ($PSBoundParameters.ContainsKey('QaRelayEndpoint')) {
    if (!$PSBoundParameters.ContainsKey('OutputPath')) {
        throw 'Specify a dedicated OutputPath for the QA relay build.'
    }
    if (![Uri]::TryCreate($QaRelayEndpoint, [UriKind]::Absolute, [ref]$qaRelay) -or
        $qaRelay.Scheme -ne 'wss' -or $qaRelay.AbsolutePath -ne '/' -or $qaRelay.UserInfo -or $qaRelay.Query -or $qaRelay.Fragment) {
        throw 'QaRelayEndpoint must be the WSS origin of the isolated test relay.'
    }
    if (Test-Path -LiteralPath $entryPath) {
        throw 'Use a new output directory for the isolated QA build.'
    }
}
if ($PSBoundParameters.ContainsKey('QaDefaultRoomCode')) {
    if (!$PSBoundParameters.ContainsKey('OutputPath') -or $DalamudInstall -or (Test-Path -LiteralPath $entryPath)) {
        throw 'Use a new dedicated manual build directory for the temporary QA room code.'
    }
    if ($QaDefaultRoomCode -notmatch '^[0-9A-HJKMNP-TV-Z]{4}(?:-[0-9A-HJKMNP-TV-Z]{4}){2}$') {
        throw 'The temporary QA room code must be a short room code.'
    }
}
$configPath = Join-Path $PSScriptRoot 'relay-endpoint.txt'
if (!$qaRelay -and (Get-FileHash -LiteralPath $configPath).Hash -ne '1A0DD96A7A47D327ED560F5DA3424C70E09FDA1F8D3D126FB0A6B7D1A0181E07') {
    throw 'The default public relay configuration differs from the validated product endpoint.'
}
$native = Join-Path $PSScriptRoot 'runtime-input/datachannel.dll'
if ((Get-FileHash -LiteralPath $native).Hash -ne '3BBD04F5AF9059DED21DD7E0A76237040463E45DF475261AB33BF281C0BA9727') {
    throw 'datachannel.dll differs from the validated R39 client dependency'
}
$project = Join-Path $PSScriptRoot 'src/source/TimelineRecorder.csproj'
$qaEndpointFile = $null
$qaRoomCodeFile = $null
try {
    if ($qaRelay) {
        $qaEndpointFile = New-TemporaryFile
        Set-Content -LiteralPath $qaEndpointFile.FullName -Value $qaRelay.AbsoluteUri -Encoding ascii -NoNewline
        $configPath = $qaEndpointFile.FullName
    }
    $buildProperties = @("-p:AaaRootDll=$rootDll", "-p:MirrorRelayConfig=$configPath")
    if ($QaDefaultRoomCode) {
        $qaRoomCodeFile = New-TemporaryFile
        Set-Content -LiteralPath $qaRoomCodeFile.FullName -Value $QaDefaultRoomCode -Encoding ascii -NoNewline
        $buildProperties += "-p:AaaDefaultRoomCodeFile=$($qaRoomCodeFile.FullName)"
    }
    & dotnet build $project -c Release -m:1 @buildProperties -o $OutputPath --nologo -clp:ErrorsOnly
    if ($LASTEXITCODE) { exit $LASTEXITCODE }
}
finally {
    if ($qaEndpointFile) { Remove-Item -LiteralPath $qaEndpointFile.FullName }
    if ($qaRoomCodeFile) { Remove-Item -LiteralPath $qaRoomCodeFile.FullName }
}
foreach ($file in 'src/LICENSE','src/THIRD_PARTY_NOTICES.md','src/THIRD_PARTY_DELTA.md') {
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot $file) -Destination $OutputPath -Force
}
Copy-Item -LiteralPath $native -Destination $OutputPath -Force
Get-ChildItem -LiteralPath (Join-Path $PSScriptRoot 'src/LICENSES') | Copy-Item -Destination (Join-Path $OutputPath 'LICENSES') -Recurse -Force
Get-ChildItem -LiteralPath (Join-Path $PSScriptRoot 'delivery/licenses') -File | Copy-Item -Destination (Join-Path $OutputPath 'LICENSES') -Force
$ktisisSource = Join-Path $PSScriptRoot 'src/third-party/ktisis'
Copy-Item -LiteralPath (Join-Path $ktisisSource 'LICENSE') -Destination (Join-Path $OutputPath 'LICENSES/Ktisis-embedded.txt') -Force
Copy-Item -LiteralPath (Join-Path $ktisisSource 'GLib/LICENSE') -Destination (Join-Path $OutputPath 'LICENSES/GLib-embedded.txt') -Force
Copy-Item -LiteralPath (Join-Path $ktisisSource 'THIRD-PARTY/KamiToolKit-LICENSE') -Destination (Join-Path $OutputPath 'LICENSES/KamiToolKit-1.1.18.txt') -Force
Get-FileHash -LiteralPath $entryPath
