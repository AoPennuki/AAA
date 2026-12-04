# Ktisis 0.4.1.2 for AAA

The companion uses the modified Ktisis source at `c2ef4d766029d37b3267252e35ebc6604d1b476a` and the GLib checkout at `e17c9609af15a24e9c9ff03929175a416834aac5`. Ktisis remains a separate Dalamud plugin with internal name `Ktisis`. Enable one Ktisis build per client.

Click **Ktisis 环境编辑器** in AAA to open Ktisis's original environment window. The original texture and weather pickers are included in the plugin and its assets. On a loaded map, `/ktisis` opens the original workspace outside GPose when the actor pose entry checks pass. Use `/ktisis off` to release the world workspace. The widened route on an ordinary client supports environment editing and binding and posing an existing actor. Ktisis's native input, animation, character redraw, camera and scripted light spawning remain gated on that route. The original GPose and local Kawari workspace paths remain available under their original conditions.

| Check | Status |
| --- | --- |
| Release build with Dalamud CN API 15.0.4.2 for x64 | PASS |
| Locked NuGet dependency audit including transitive dependencies | PASS |
| Compiled companion room overlay accepts valid values and preserves authored weather, clock and day | PASS |
| Four original native environment signatures verified against installed CN 7.59 PE | PASS |
| Environment copy field-layout proof and four selective actor pose hook fingerprints against installed CN 7.59 PE | PASS |
| Open environment from AAA, thumbnail selection, visible sky change and restore on live CN 7.59 | NOT RUN |
| Open outside-GPose workspace, bind/pose/release actor and zone transition on live CN 7.59 | NOT RUN |
| Apply room weather and time in two live clients | NOT RUN |

Build using .NET 10 and the Dalamud CN runtime assembly directory with its trailing slash set explicitly. This property also selects the SDK for GLib.

```powershell
$dalamudSdk = (Join-Path $env:APPDATA 'XIVLauncherCN/addon/Hooks/15.0.4.2') + '/'
dotnet build Ktisis/Ktisis.csproj -c Release -p:Platform=x64 "-p:DalamudLibPath=$dalamudSdk"
```

KamiToolKit 1.1.18 removes the old ImageSharp dependency and retains the overlay API used by Ktisis. Ktisis, GLib and KamiToolKit license texts accompany the binaries and corresponding source.
