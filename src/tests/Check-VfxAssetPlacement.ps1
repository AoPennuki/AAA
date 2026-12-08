# Runs the compiled AAA placement reader against the installed CN SqPack. No client or renderer is opened.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$AssemblyPath,
    [Parameter(Mandatory)][string]$SqPack,
    [string]$SdkPath = (Join-Path $env:APPDATA 'XIVLauncherCN/addon/Hooks/15.0.4.0')
)

$ErrorActionPreference = 'Stop'
$dll = (Resolve-Path -LiteralPath $AssemblyPath).Path
$gameDataPath = (Resolve-Path -LiteralPath $SqPack).Path
[void][Reflection.Assembly]::LoadFrom((Join-Path $SdkPath 'Lumina.dll'))
$plugin = [Reflection.Assembly]::LoadFrom($dll)
$reader = $plugin.GetType('TimelineRecorder.Game.SceneVfxPlacement', $true)
$detect = $reader.GetMethod('Detect', [Reflection.BindingFlags]'NonPublic, Static')
$game = [Lumina.GameData]::new($gameDataPath, [Lumina.LuminaOptions]::new())
try {
    $cases = [ordered]@{
        'vfx/monster/gimmick/eff/a2fb_2_boss_gimmick01_t0t.avfx' = 'ActorVfx'
        'bgcommon/vfx/eff/w_fire0003by.avfx' = 'StaticVfx'
        'vfx/common/eff/heart_1t0h.avfx' = 'ActorVfx'
    }
    $results = foreach ($path in $cases.Keys) {
        $resource = $game.GetFile($path)
        if ($null -eq $resource) { throw "No installed resource at $path" }
        [byte[]]$bytes = $resource.Data
        $inputBytes = [ReadOnlyMemory[byte]]::new($bytes)
        $actual = $detect.Invoke($null, [object[]]@($inputBytes))
        if ($actual -ne $cases[$path]) { throw "AAA placed $path as $actual (expected $($cases[$path]))."}
        [ordered]@{
            path = $path
            bytes = $bytes.Length
            sha256 = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($bytes))
            placement = $actual.ToString()
        }
    }
    [ordered]@{
        check = 'Compiled placement reader, installed SqPack'
        assemblySha256 = (Get-FileHash -LiteralPath $dll).Hash
        gameVersion = (Get-Content -Raw -LiteralPath (Join-Path (Split-Path -Parent $gameDataPath) 'ffxivgame.ver')).Trim()
        resources = @($results)
    } | ConvertTo-Json -Depth 4
}
finally {
    $game.Dispose()
}
