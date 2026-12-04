param(
    [string]$OutputPath = (Join-Path $PSScriptRoot 'validation/build'),
    [switch]$EnableNativeStageQa,
    [switch]$UseLocalRelay,
    [string]$QaRelayEndpoint
)
$ErrorActionPreference = 'Stop'
$qaRelay = $null
if ($PSBoundParameters.ContainsKey('QaRelayEndpoint')) {
    if ($UseLocalRelay -or !$PSBoundParameters.ContainsKey('OutputPath')) {
        throw 'Specify a dedicated OutputPath for the QA relay build. UseLocalRelay and QaRelayEndpoint are mutually exclusive.'
    }
    if (![Uri]::TryCreate($QaRelayEndpoint, [UriKind]::Absolute, [ref]$qaRelay) -or
        $qaRelay.Scheme -ne 'wss' -or $qaRelay.AbsolutePath -ne '/' -or $qaRelay.UserInfo -or $qaRelay.Query -or $qaRelay.Fragment) {
        throw 'QaRelayEndpoint must be the WSS origin of the isolated test relay.'
    }
    if (Test-Path -LiteralPath (Join-Path $OutputPath 'AAA.dll')) {
        throw 'Use a new output directory for the isolated QA build.'
    }
}
$configPath = Join-Path $PSScriptRoot 'relay-endpoint.txt'
if (!$UseLocalRelay -and !$qaRelay -and (Get-FileHash -LiteralPath $configPath).Hash -ne '1A0DD96A7A47D327ED560F5DA3424C70E09FDA1F8D3D126FB0A6B7D1A0181E07') {
    throw 'The v3 relay endpoint differs from the validated R39 production endpoint'
}
$native = Join-Path $PSScriptRoot 'runtime-input/datachannel.dll'
if ((Get-FileHash -LiteralPath $native).Hash -ne '3BBD04F5AF9059DED21DD7E0A76237040463E45DF475261AB33BF281C0BA9727') {
    throw 'datachannel.dll differs from the validated R39 client dependency'
}
if ($UseLocalRelay) { $configPath = "" }
$project = Join-Path $PSScriptRoot 'src/source/TimelineRecorder.csproj'
# Native zone rebuild crashed the CN client after dispatch. Keep it in opt-in isolation builds.
$nativeStageQa = $EnableNativeStageQa.IsPresent.ToString().ToLowerInvariant()
$qaEndpointFile = $null
try {
    if ($qaRelay) {
        $qaEndpointFile = New-TemporaryFile
        Set-Content -LiteralPath $qaEndpointFile.FullName -Value $qaRelay.AbsoluteUri -Encoding ascii -NoNewline
        $configPath = $qaEndpointFile.FullName
    }
    & dotnet build $project -c Release -p:AaaRootDll=true -p:IntegrateHMapSync=true "-p:HMapSyncImmediateStageQa=$nativeStageQa" -p:HideActorMirror=false -p:RestoreLockedMode=true "-p:MirrorRelayConfig=$configPath" -o $OutputPath --nologo -clp:ErrorsOnly
    if ($LASTEXITCODE) { exit $LASTEXITCODE }
}
finally {
    if ($qaEndpointFile) { Remove-Item -LiteralPath $qaEndpointFile.FullName }
}
foreach ($file in 'src/LICENSE','src/THIRD_PARTY_NOTICES.md','src/THIRD_PARTY_DELTA.md') {
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot $file) -Destination $OutputPath -Force
}
Copy-Item -LiteralPath $native -Destination $OutputPath -Force
Get-ChildItem -LiteralPath (Join-Path $PSScriptRoot 'src/LICENSES') | Copy-Item -Destination (Join-Path $OutputPath 'LICENSES') -Recurse -Force
$ktisisSource = Join-Path $PSScriptRoot 'src/third-party/ktisis'
Copy-Item -LiteralPath (Join-Path $ktisisSource 'LICENSE') -Destination (Join-Path $OutputPath 'LICENSES/Ktisis-embedded.txt') -Force
Copy-Item -LiteralPath (Join-Path $ktisisSource 'GLib/LICENSE') -Destination (Join-Path $OutputPath 'LICENSES/GLib-embedded.txt') -Force
Copy-Item -LiteralPath (Join-Path $ktisisSource 'THIRD-PARTY/KamiToolKit-LICENSE') -Destination (Join-Path $OutputPath 'LICENSES/KamiToolKit-1.1.18.txt') -Force
Get-FileHash -LiteralPath (Join-Path $OutputPath 'AAA.dll')
