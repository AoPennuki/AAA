#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using Dalamud.Plugin.Services;
using Lumina.Data;
using Lumina.Data.Files;

namespace TimelineRecorder.Game;

internal sealed class EtheirysMaterialPause : IDisposable
{
    private const string Tag = "AAA.Etheirys.MaterialPause";
    private const int Priority = 0;
    private readonly IDalamudPluginInterface plugin;
    private readonly IDataManager data;
    private readonly IPluginLog log;
    // These Penumbra V5 IPCs expose plain int status codes to all plugin load contexts.
    private readonly ICallGateSubscriber<string, Dictionary<string, string>, string, int, int> add;
    private readonly ICallGateSubscriber<string, int, int> remove;
    private readonly ICallGateSubscriber<string, string> resolve;
    private readonly ICallGateSubscriber<bool> enabled;
    private Dictionary<string, string>? files;
    private bool registered;

    internal EtheirysMaterialPause(IDalamudPluginInterface plugin, IDataManager data, IPluginLog log)
    {
        this.plugin = plugin;
        this.data = data;
        this.log = log;
        add = plugin.GetIpcSubscriber<string, Dictionary<string, string>, string, int, int>("Penumbra.AddTemporaryModAll.V5");
        remove = plugin.GetIpcSubscriber<string, int, int>("Penumbra.RemoveTemporaryModAll.V5");
        resolve = plugin.GetIpcSubscriber<string, string>("Penumbra.ResolveDefaultPath");
        enabled = plugin.GetIpcSubscriber<bool>("Penumbra.GetEnabledState");
    }

    internal bool TryPrepare(out string error)
    {
        error = "";
        try
        {
            if (!add.HasFunction || !remove.HasFunction || !resolve.HasFunction || !enabled.HasFunction || !enabled.InvokeFunc())
            {
                error = "暂停亚伊太利斯的材质旋转需要启用支持临时资源映射的 Penumbra。";
                return false;
            }
            files ??= PrepareFiles();
            if (registered && Matches(files)) return true;

            // Never replace an original game path or a path already owned by another mod.
            foreach (var path in files.Keys)
                if (!string.Equals(resolve.InvokeFunc(path), path, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("亚伊太利斯的私有资源路径已被占用。");

            var result = add.InvokeFunc(Tag, files, string.Empty, Priority);
            if (result != 0)
                throw new InvalidOperationException($"Penumbra 未注册暂停材质（{result}）。");
            registered = true;
            if (Matches(files)) return true;

            Dispose();
            throw new InvalidDataException("当前 Penumbra 集合未应用暂停材质。");
        }
        catch (Exception exception)
        {
            error = exception.Message;
            log.Warning(exception, "Could not prepare Etheirys paused material aliases");
            return false;
        }
    }

    private bool Matches(Dictionary<string, string> paths) => paths.All(pair =>
        string.Equals(resolve.InvokeFunc(pair.Key).Replace('\\', '/'), pair.Value.Replace('\\', '/'),
            StringComparison.OrdinalIgnoreCase));

    private Dictionary<string, string> PrepareFiles()
    {
        var local = plugin.ConfigDirectory.CreateSubdirectory("EtheirysMaterialPause");
        return new Dictionary<string, string>
        {
            [EtheirysAssets.PausedModel] = Stage(EtheirysAssets.PausedModel, EtheirysAssets.ModelVariant(Read<MdlFile>(EtheirysAssets.Model))),
            [EtheirysAssets.PausedMaterial] = Stage(EtheirysAssets.PausedMaterial, EtheirysAssets.MaterialVariant(Read<MtrlFile>(EtheirysAssets.Material))),
            [EtheirysAssets.PausedGroup] = Stage(EtheirysAssets.PausedGroup, EtheirysAssets.GroupVariant(Read<SgbFile>(EtheirysAssets.Group).Data)),
        };

        string Stage(string alias, byte[] bytes)
        {
            if (data.FileExists(alias)) throw new InvalidDataException("暂停材质路径与当前游戏资源冲突。");
            var path = Path.Combine(local.FullName, Convert.ToHexString(SHA256.HashData(bytes)) + Path.GetExtension(alias));
            if (!File.Exists(path) || !File.ReadAllBytes(path).AsSpan().SequenceEqual(bytes)) File.WriteAllBytes(path, bytes);
            return path;
        }
    }

    private T Read<T>(string path) where T : FileResource =>
        data.GetFile<T>(path) ?? throw new FileNotFoundException("无法读取亚伊太利斯原版资源。", path);

    public void Dispose()
    {
        if (!registered) return;
        registered = false;
        try
        {
            if (remove.HasFunction && remove.InvokeFunc(Tag, Priority) is not (0 or 1 or 3))
                log.Warning("Penumbra did not remove the Etheirys paused material aliases");
        }
        catch (Exception exception)
        {
            log.Warning(exception, "Could not remove Etheirys paused material aliases");
        }
    }
}
