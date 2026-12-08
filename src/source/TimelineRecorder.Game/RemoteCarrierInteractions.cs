// Ported from native-local-carrier-candidate-20261206/Source/ProbeInteractions.cs (AAA V1.1.0).
#nullable enable
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using FFXIVClientStructs.FFXIV.Client.System.String;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Component.Shell;
using Lumina.Excel.Sheets;

namespace TimelineRecorder.Game;

internal interface IRemoteCarrierInteractions : IDisposable
{
    void Install();
}

internal sealed unsafe class RemoteCarrierInteractions(IGameInteropProvider interop, IDataManager data,
    Func<nint, bool> ownsAddress, Func<ulong, bool> ownsObjectId) : IRemoteCarrierInteractions
{
    private delegate void OpenTargetMenu(AgentHUD* agent, GameObject* target);
    private delegate void OpenContextMenu(AgentContext* agent, bool bindToOwner, bool closeExisting);
    private delegate void ExecuteText(ShellCommandModule* shell, Utf8String* text, UIModule* ui);

    [return: MarshalAs(UnmanagedType.U1)]
    private delegate bool UseActionGuard(ActionManager* self, ActionType type, uint action, ulong target, uint extra, ActionManager.UseActionMode mode, uint combo, bool* area);
    [return: MarshalAs(UnmanagedType.U1)]
    private delegate bool ExecuteActionGuard(ActionManager* self, ActionType type, uint action, ulong target, System.Numerics.Vector3* location, uint extra, byte a7);
    private Hook<UseActionGuard>? useAction;
    private Hook<ExecuteActionGuard>? executeAction;
    private Hook<OpenTargetMenu>? targetMenu;
    private Hook<OpenContextMenu>? contextMenu;
    private Hook<ExecuteText>? textCommands;
    private Dictionary<string, string> commands = new(StringComparer.OrdinalIgnoreCase);

    public void Install()
    {
        if (executeAction?.IsEnabled == true)
            return;

        commands = LoadInteractionCommands();
        try
        {
            targetMenu = interop.HookFromAddress<OpenTargetMenu>(Required(AgentHUD.Addresses.OpenContextMenuFromTarget.Value), OnTargetMenu);
            contextMenu = interop.HookFromAddress<OpenContextMenu>(Required(AgentContext.Addresses.OpenContextMenu.Value), OnContextMenu);
            textCommands = interop.HookFromAddress<ExecuteText>(Required(ShellCommandModule.Addresses.ExecuteCommandInner.Value), OnExecuteText);
            useAction = interop.HookFromAddress<UseActionGuard>(Required(ActionManager.Addresses.UseAction.Value), OnUseAction);
            executeAction = interop.HookFromAddress<ExecuteActionGuard>(Required(ActionManager.Addresses.UseActionLocation.Value), OnExecuteAction);
            targetMenu.Enable();
            contextMenu.Enable();
            textCommands.Enable();
            useAction.Enable();
            executeAction.Enable();
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private static nint Required(nint address) => address != 0 ? address :
        throw new InvalidOperationException("A native interaction entry point could not be resolved for this client.");

    private bool Owns(GameObject* target) => ownsAddress((nint)target);

    // The carrier is a presentation actor, never a combat target.
    // Ambiguous implicit-target actions are rejected when the carrier is selected.
    private bool IsCarrierAction(ulong targetId)
    {
        if (ownsObjectId(targetId))
            return true;
        if (targetId != 0 && targetId != 0xE0000000)
            return false;
        var targets = TargetSystem.Instance();
        return targets != null && Owns(targets->GetTargetObject());
    }

    private bool OnUseAction(ActionManager* self, ActionType type, uint action, ulong target,
        uint extra, ActionManager.UseActionMode mode, uint combo, bool* area)
    {
        if (IsCarrierAction(target))
        {
            if (area != null) *area = false;
            return false;
        }
        return useAction!.Original(self, type, action, target, extra, mode, combo, area);
    }

    private bool OnExecuteAction(ActionManager* self, ActionType type, uint action, ulong target,
        System.Numerics.Vector3* location, uint extra, byte a7)
    {
        if (IsCarrierAction(target))
        {
            return false;
        }
        return executeAction!.Original(self, type, action, target, location, extra, a7);
    }

    private void OnTargetMenu(AgentHUD* agent, GameObject* target)
    {
        // The context menu includes name-based requests. Stop them while their exact actor is still known.
        if (Owns(target))
        {
            return;
        }
        targetMenu!.Original(agent, target);
    }

    private void OnContextMenu(AgentContext* agent, bool bindToOwner, bool closeExisting)
    {
        if (agent != null && ownsObjectId(agent->TargetObjectId.Id))
        {
            return;
        }
        contextMenu!.Original(agent, bindToOwner, closeExisting);
    }

    private void OnExecuteText(ShellCommandModule* shell, Utf8String* text, UIModule* ui)
    {
        if (text != null && IsCarrierInteraction(text->ToString()))
        {
            return;
        }

        textCommands!.Original(shell, text, ui);
    }

    private bool IsCarrierInteraction(string text)
    {
        var command = TakeWord(text.AsSpan(), out var tail);
        if (!commands.TryGetValue(command.ToString(), out var canonical))
            return false;

        var recipient = TakeWord(tail, out tail);
        if (canonical is "/friendlist" or "/blacklist")
        {
            // The entry point only needs to suppress requests and account changes. Keep list/response commands.
            if (!recipient.Equals("add", StringComparison.OrdinalIgnoreCase) &&
                !recipient.Equals("加入", StringComparison.Ordinal) &&
                !recipient.Equals("添加", StringComparison.Ordinal) &&
                !recipient.Equals("新增", StringComparison.Ordinal))
                return false;
            recipient = TakeWord(tail, out _);
        }

        recipient = recipient.Trim('"');
        var targets = TargetSystem.Instance();
        if (targets == null)
            return false;
        if (recipient.IsEmpty || recipient.Equals("<t>", StringComparison.OrdinalIgnoreCase) ||
            recipient.Equals("<target>", StringComparison.OrdinalIgnoreCase))
            return Owns(targets->GetTargetObject());
        if (recipient.Equals("<mo>", StringComparison.OrdinalIgnoreCase) ||
            recipient.Equals("<mouse>", StringComparison.OrdinalIgnoreCase))
            return Owns(targets->MouseOverTarget) || Owns(targets->MouseOverNameplateTarget);
        if (recipient.Equals("<f>", StringComparison.OrdinalIgnoreCase) ||
            recipient.Equals("<focus>", StringComparison.OrdinalIgnoreCase))
            return Owns(targets->FocusTarget);
        if (recipient.Equals("<lt>", StringComparison.OrdinalIgnoreCase) ||
            recipient.Equals("<lasttarget>", StringComparison.OrdinalIgnoreCase))
            return Owns(targets->PreviousTarget);

        // A typed name, even one shared by two actors, is not a carrier identity.
        return false;
    }

    private static ReadOnlySpan<char> TakeWord(ReadOnlySpan<char> input, out ReadOnlySpan<char> tail)
    {
        input = input.TrimStart();
        var split = input.IndexOfAny(' ', '\t', '\u3000');
        tail = split < 0 ? [] : input[(split + 1)..].TrimStart();
        return split < 0 ? input : input[..split];
    }

    private Dictionary<string, string> LoadInteractionCommands()
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["/trade"] = "/trade", ["/invite"] = "/invite", ["/friendlist"] = "/friendlist",
            ["/flist"] = "/friendlist", ["/blacklist"] = "/blacklist", ["/blist"] = "/blacklist",
            ["/meldrequest"] = "/meldrequest", ["/tell"] = "/tell", ["/t"] = "/tell",
            ["/duel"] = "/duel", ["/ridepillion"] = "/ridepillion"
        };

        // The Chinese data carries both its localized commands and the English aliases.
        foreach (var row in data.GetExcelSheet<TextCommand>())
        {
            var aliases = new[] { row.Command.ExtractText(), row.Alias.ExtractText(),
                row.ShortCommand.ExtractText(), row.ShortAlias.ExtractText() };
            var standard = Array.Find(aliases, result.ContainsKey);
            if (standard == null)
                continue;

            foreach (var alias in aliases)
            {
                if (alias.StartsWith('/'))
                    result.TryAdd(alias, result[standard]);
            }
        }
        return result;
    }

    public void Dispose()
    {
        executeAction?.Dispose();
        useAction?.Dispose();
        textCommands?.Dispose();
        contextMenu?.Dispose();
        targetMenu?.Dispose();
        executeAction = null;
        useAction = null;
        textCommands = null;
        contextMenu = null;
        targetMenu = null;
    }
}
