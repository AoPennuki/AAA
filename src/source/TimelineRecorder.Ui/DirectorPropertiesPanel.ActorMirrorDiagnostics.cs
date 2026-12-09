#nullable enable
using System;
using System.IO;
using Dalamud.Bindings.ImGui;
using TimelineRecorder.Mirror;

namespace TimelineRecorder.Ui;

internal sealed partial class DirectorPropertiesPanel
{
    private void DrawRelayDiagnostics(AaaMirrorRuntime relay, AaaMirrorRuntime.View room)
    {
        var trace = relay.TraceInfo;
        if (!room.HasRoom && trace.Frames == 0) return;
        if (!UiLayout.Header(UiText.T("联机诊断", "Network Diagnostics"), initialOpen: false)) return;
        if (room.HasRoom) relay.WatchNetworkDiagnostics();

        bool recording = trace.Recording;
        if (room.HasRoom && ImGui.Checkbox(UiText.T("录制逐帧诊断", "Record per-frame diagnostics"), ref recording))
            relay.SetDiagnosticsRecording(recording);
        ImGui.TextDisabled($"已记录 {trace.Frames} 帧");
        ImGui.SameLine();
        ImGui.BeginDisabled(trace.Frames == 0 || relay.ExportingTrace);
        if (ImGui.SmallButton(UiText.T("导出", "Export") + "##relay_diagnostics"))
            window.OpenSaveFile("导出联机诊断", ".jsonl",
                Path.ChangeExtension(controller.SceneProjectPath, ".network.jsonl"), relay.ExportNetworkTrace);
        ImGui.EndDisabled();
        if (relay.ExportStatus is { } exported) ImGui.TextWrapped(exported);
        if (!room.HasRoom) return;
        if (relay.NetworkDiagnostics is not { } report)
        {
            ImGui.TextDisabled("正在采集…");
            return;
        }

        ImGui.TextWrapped($"中继确认 RTT {Milliseconds(report.Publisher.AckMilliseconds)} · 距上次确认 {Milliseconds(report.Publisher.AckAgeMilliseconds)}");
        if (report.Rates is { } rates)
        {
            ImGui.TextWrapped($"发送 {rates.SentPerSecond:F1} 条/秒 · {rates.SentBytesPerSecond / 1024:F1} KiB/s");
            ImGui.TextWrapped($"接收 {rates.ReceivedPerSecond:F1} 条/秒 · {rates.ReceivedBytesPerSecond / 1024:F1} KiB/s");
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("按发布与订阅 WebSocket 的 UTF-8 消息体计量，含协议字段。");
        }
        ImGui.TextWrapped($"接收队列 {report.ReceiveQueueBeforeDrain} → {report.ReceiveQueueNow} · 峰值 {report.ReceiveQueuePeak} · 等待入队 {report.BlockedEnqueues}");
        ImGui.TextWrapped(UiText.T(
            $"发送待处理 {report.PendingSends} · 在途 {report.InFlight} · 已合并帧 {report.Coalesced} · 未送达事件 {report.CueLoss}",
            $"Queued {report.PendingSends} · In flight {report.InFlight} · Frames merged {report.Coalesced} · Undelivered events {report.CueLoss}",
            $"送信待ち {report.PendingSends} · 送信中 {report.InFlight} · 統合フレーム {report.Coalesced} · 未配信イベント {report.CueLoss}"));
        ImGui.TextWrapped($"接收去重 {report.Subscriber.Duplicates} · 本帧游戏线程应用 {report.ApplyMilliseconds:F3} ms");
        ImGui.TextWrapped($"累计编码 {report.Publisher.SerializeMilliseconds + report.Subscriber.SerializeMilliseconds:F2} ms · 解码 {report.Publisher.ParseMilliseconds + report.Subscriber.ParseMilliseconds:F2} ms");

        foreach (var actor in report.Actors)
        {
            var role = Array.Find(room.Roster.Roles, role => role.Id == actor.Role);
            if (!ImGui.TreeNode($"{role?.Name ?? "演员"}###network_diagnostics_{actor.Role:N}")) continue;
            string owner = actor.Controller is { } member
                ? Array.Find(room.Roster.Members, user => user.Id == member)?.Name ?? (member == Guid.Empty ? "房主" : "成员")
                : "待确认";
            ImGui.TextWrapped($"控制者 {owner} · 世代 {actor.ControlEpoch?.ToString() ?? "—"}");
            if (actor.Published is { } source)
                ImGui.TextWrapped($"已确认源帧 #{source.DeliverySequence} · 采集至确认 {Milliseconds(source.CaptureToAckMs)}");
            if (actor.Received is { } received && actor.Applied is { } applied)
                ImGui.TextWrapped($"已收到 #{received.DeliverySequence} · 播放取样 #{applied.DeliverySequence}{(applied.FollowingSequence is { } following ? $" → #{following}" : "")}");
            if (actor.Motion is { } motion)
            {
                ImGui.TextWrapped($"快照 {motion.Frames} · 可播放 {motion.AheadMs:F0} ms · 目标 {motion.TargetMs:F0} ms");
                ImGui.TextWrapped($"抖动 {motion.JitterMs:F1} ms · 距最新快照 {Milliseconds(motion.ReceiveAgeMs)} · 估计播放年龄 {Milliseconds(motion.DisplayAgeMs)}");
                ImGui.TextWrapped($"耗尽 {motion.Exhaustions}{(motion.Exhausted ? "（当前耗尽）" : "")} · 过期 {motion.Stale} · 重复 {motion.Duplicates}");
                ImGui.TextWrapped($"同刻位置校正 {motion.PositionCorrections} · 最近幅度 {motion.LastCorrectionUnits?.ToString("F3") ?? "—"} · 待播事件 {actor.PendingCues}");
            }
            if (actor.Game is { } game)
            {
                ImGui.TextWrapped($"根位移写入 {game.RootWrites} · 位置读回偏差 {game.RootErrorUnits?.ToString("F3") ?? "—"}");
                ImGui.TextWrapped($"动作启动 {game.AnimationStarts} · 同动作重触发 {game.SameAnimationRestarts}");
            }
            ImGui.TreePop();
        }
    }

    private static string Milliseconds(double? value) => value is { } ms ? $"{ms:F1} ms" : "—";
}
