#nullable enable
using System;
using System.Buffers.Binary;
using System.IO;
using System.Runtime.InteropServices;
using Anamnesis.Memory;
using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using TimelineRecorder.Ui;

namespace TimelineRecorder.Game;

internal sealed unsafe class NativeDutyReplay(IGameInteropProvider interop, ISigScanner scanner, IPluginLog log) : IDisposable
{
    private const string PlaybackUpdateSignature =
        "48 8B C4 53 48 81 EC F0 00 00 00 F6 81 43 07 00 00 04 48 8B D9 0F 84";
    private const string SegmentLookupSignature =
        "48 39 43 38 0F 83 ?? ?? ?? ?? 48 8B 4B 30 48 8B 93 20 04 00 00 48 3B CA";
    private const int SegmentTestOffset = 0x47;
    private const int DataCursorOffset = 0x38;
    private const int ReplayHeaderOffset = 0x48;
    private const int SelectedChapterOffset = 0x734;
    private const int ControlsOffset = 0x743;
    private const byte Playing = 4;
    private const byte Paused = 8;
    private delegate void PlaybackUpdate(nint module);
    [ThreadStatic] private static NativeDutyReplay? updateOwner;

    private Hook<PlaybackUpdate>? playback;
    private nint lookupAddress;
    private byte[]? originalLookup;
    private byte[]? streamedLookup;
    private NativeDutyReplayFile? replay;
    private nint boundModule;
    private bool ownsPause;
    private bool patched;
    private int waits;
    private long reads;
    private string? status;

    internal string Status => replay is { } file
        ? status + UiText.T(
            $" 已缓冲 {file.ReadyBytes:N0}/{file.ReplayBytes:N0} 字节，原生取段 {reads:N0} 次，等待 {waits} 次。",
            $" Buffered {file.ReadyBytes:N0}/{file.ReplayBytes:N0} bytes, {reads:N0} native reads, {waits} waits.",
            $" バッファ済み {file.ReadyBytes:N0}/{file.ReplayBytes:N0} バイト、読み込み {reads:N0} 回、待機 {waits} 回。")
        : status ?? UiText.T("等待选择录像。", "Choose a recording.", "リプレイファイルを選択してください。");

    internal void LoadReplay(string path)
    {
        if (!LocalGameTransport.IsDetached())
            throw new InvalidOperationException(UiText.T("原生增量回放需要已脱离游戏服务器的本地回放场景。",
                "Native incremental replay requires a local replay session detached from the game server.",
                "ネイティブの追加読み込みには、ゲームサーバーから切断されたローカルのリプレイセッションが必要です。"));
        if (!Path.IsPathFullyQualified(path)) throw new ArgumentException(UiText.T("请输入录像的完整本地路径。",
            "Enter the full local path to the recording.", "リプレイファイルのローカルのフルパスを入力してください。"));
        var candidate = NativeDutyReplayFile.Open(path);
        try
        {
            candidate.ReadAvailable();
            if (playback == null) Initialize();
            if (!RestoreLookup()) throw new InvalidOperationException("无法恢复原生取段指令。");
            if (!playback!.IsEnabled) playback.Enable();
        }
        catch
        {
            candidate.Dispose();
            throw;
        }
        ReleaseReplay();
        replay = candidate;
        reads = 0;
        waits = 0;
        status = UiText.T("已读取录像头。请在游戏任务回放中播放同一份原始录像。",
            "Recording header loaded. Play the matching original recording in Duty Recorder.",
            "ヘッダーを読み込みました。コンテンツリプレイで同じ記録を再生してください。");
    }

    private void Initialize()
    {
        nint module = scanner.Module.BaseAddress;
        if (!scanner.TryScanText(PlaybackUpdateSignature, out var entry) ||
            !scanner.TryScanText(SegmentLookupSignature, out var lookup) ||
            entry < module || lookup <= entry || lookup - entry > 0x800)
            throw new InvalidOperationException("当前客户端的原生回放更新或取段入口不可用。");

        var bytes = new ReadOnlySpan<byte>((void*)lookup, 24);
        var continuation = new ReadOnlySpan<byte>((void*)(lookup + SegmentTestOffset), 9);
        if (!bytes[..6].SequenceEqual(new byte[] { 0x48, 0x39, 0x43, 0x38, 0x0F, 0x83 }) ||
            !bytes[10..].SequenceEqual(new byte[] { 0x48, 0x8B, 0x4B, 0x30, 0x48, 0x8B, 0x93, 0x20, 0x04, 0, 0, 0x48, 0x3B, 0xCA }) ||
            !continuation[..5].SequenceEqual(new byte[] { 0x4D, 0x85, 0xF6, 0x0F, 0x84 }) ||
            10 + BinaryPrimitives.ReadInt32LittleEndian(bytes[6..]) !=
                SegmentTestOffset + 9 + BinaryPrimitives.ReadInt32LittleEndian(continuation[5..]) ||
            !new ReadOnlySpan<byte>((void*)entry, 21).SequenceEqual(new byte[]
                { 0x48, 0x8B, 0xC4, 0x53, 0x48, 0x81, 0xEC, 0xF0, 0, 0, 0, 0xF6, 0x81, 0x43, 0x07, 0, 0, 0x04, 0x48, 0x8B, 0xD9 }))
            throw new InvalidOperationException("原生回放指令已变化或已被其他回放组件接管。");

        // Windows x64 call site: module in RBX, result in R14, with existing
        // shadow space. Resume at the native null check and dispatch unchanged.
        byte[] replacement = [
            0x48, 0x89, 0xD9, 0x48, 0xB8, 0, 0, 0, 0, 0, 0, 0, 0,
            0xFF, 0xD0, 0x49, 0x89, 0xC6, 0xE9, SegmentTestOffset - 23, 0, 0, 0, 0x90,
        ];
        BinaryPrimitives.WriteInt64LittleEndian(replacement.AsSpan(5),
            (long)(delegate* unmanaged<nint, nint>)&GetReplayDataSegment);
        originalLookup = bytes.ToArray();
        streamedLookup = replacement;
        lookupAddress = lookup;
        playback = interop.HookFromAddress<PlaybackUpdate>(entry, OnPlaybackUpdate);
    }

    private void OnPlaybackUpdate(nint module)
    {
        var original = playback!.Original;
        if (updateOwner != null)
        {
            original(module);
            return;
        }

        bool stream = false;
        try
        {
            stream = PrepareUpdate(module);
            if (stream)
            {
                updateOwner = this;
                patched = true;
                MemoryService.WriteExecutable(lookupAddress, streamedLookup!);
            }
        }
        catch (Exception error)
        {
            stream = false;
            RestoreLookup();
            ReportFailure(error);
        }

        try { original(module); }
        finally
        {
            if (stream) RestoreLookup();
            if (updateOwner == this) updateOwner = null;
        }
    }

    private bool PrepareUpdate(nint module)
    {
        if (!RestoreLookup() || replay is not { } file || module == 0) return false;
        if (!LocalGameTransport.IsDetached())
        {
            ReleaseReplay(clearPause: false);
            status = UiText.T("本地回放场景已失去隔离，已交还原生读取。",
                "The local replay is no longer detached. The game has resumed reading the original recording.",
                "ローカルリプレイの切断状態が解除されました。ゲーム側の読み込みに戻しました。");
            return false;
        }
        byte* controls = (byte*)module + ControlsOffset;
        if ((*controls & Playing) == 0)
        {
            if (boundModule != 0)
            {
                status = UiText.T("原生任务回放已结束。", "Native replay ended.", "ネイティブリプレイが終了しました。");
                ReleaseReplay(clearPause: false);
            }
            return false;
        }
        if (*(int*)module != file.GameBuild ||
            !file.Matches(new ReadOnlySpan<byte>((void*)(module + ReplayHeaderOffset), NativeDutyReplayFile.HeaderSize)))
        {
            if (boundModule != 0) ReleaseReplay(clearPause: false);
            status = UiText.T("等待与增量数据源匹配的原生录像。",
                "Waiting for the matching native recording.", "一致するネイティブリプレイを待機しています。");
            return false;
        }
        if (boundModule != 0 && boundModule != module)
        {
            ReleaseReplay(clearPause: false);
            status = UiText.T("原生回放会话已更换。", "The native replay session changed.",
                "ネイティブリプレイセッションが切り替わりました。");
            return false;
        }
        if (boundModule == 0) log.Information("AAA attached to native duty replay. Build {Build}.", file.GameBuild);
        boundModule = module;
        file.ReadAvailable();

        long offset = *(long*)(module + DataCursorOffset);
        if (offset < 0 || offset > file.ReplayBytes ||
            (offset < file.ReadyBytes && file.GetReplayDataSegment(offset) == null))
            throw new InvalidDataException("原生回放游标没有对齐录像段。");

        if (!new ReadOnlySpan<byte>((void*)lookupAddress, originalLookup!.Length).SequenceEqual(originalLookup))
            throw new InvalidOperationException("原生取段指令被其他回放组件修改。");

        bool waiting = offset >= file.ReadyBytes && !file.Complete;
        if (waiting && *(byte*)(module + SelectedChapterOffset) >= 64)
        {
            if ((*controls & Paused) == 0)
            {
                *controls |= Paused;
                ownsPause = true;
                waits++;
                log.Information("AAA native duty replay is buffering at byte {Offset}.", offset);
            }
        }
        else if (ownsPause)
        {
            *controls &= unchecked((byte)~Paused);
            ownsPause = false;
            log.Information("AAA native duty replay resumed at byte {Offset}.", offset);
        }
        status = waiting
            ? UiText.T("原生回放正在等待后续录像段。", "Waiting for more replay segments.", "次のリプレイデータを待機しています。")
            : UiText.T("正在使用游戏原生任务回放。", "Native replay is playing.", "ネイティブリプレイを再生中です。");
        return true;
    }

    [UnmanagedCallersOnly]
    private static nint GetReplayDataSegment(nint module)
    {
        var owner = updateOwner;
        if (owner == null || owner.boundModule != module || owner.replay is not { } file) return 0;
        var segment = file.GetReplayDataSegment(*(long*)(module + DataCursorOffset));
        if (segment != null) owner.reads++;
        return (nint)segment;
    }

    private bool RestoreLookup()
    {
        if (!patched) return true;
        try { MemoryService.WriteExecutable(lookupAddress, originalLookup!); }
        catch (Exception error)
        {
            string failure = UiText.T("原生取段指令恢复失败。", "Could not restore native replay reads.",
                "ゲーム側のリプレイ読み込みを復元できませんでした。");
            if (status != failure)
                log.Error(error, "AAA could not restore the original duty-replay segment lookup.");
            status = failure;
            return false;
        }
        patched = false;
        return true;
    }

    internal void Stop()
    {
        if (!RestoreLookup()) return;
        ReleaseReplay();
        if (playback is { IsEnabled: true }) playback.Disable();
        status = UiText.T("已交还游戏原生录像读取。", "The game has resumed reading the original recording.",
            "ゲーム側のリプレイ読み込みに戻しました。");
    }

    private void ReportFailure(Exception error)
    {
        ReleaseReplay();
        status = error.Message;
        log.Warning(error, "AAA native duty replay stream stopped.");
    }

    private void ReleaseReplay(bool clearPause = true)
    {
        if (clearPause && ownsPause && boundModule != 0)
        {
            byte* controls = (byte*)boundModule + ControlsOffset;
            *controls &= unchecked((byte)~Paused);
        }
        ownsPause = false;
        boundModule = 0;
        replay?.Dispose();
        replay = null;
    }

    public void Dispose()
    {
        Stop();
        playback?.Dispose();
        playback = null;
    }
}
