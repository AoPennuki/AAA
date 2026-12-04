using System;
using System.Collections.Generic;
using System.Linq;

using Dalamud.Bindings.ImGui;
using Dalamud.Game.Command;
using Dalamud.Interface.ImGuiNotification;
using Dalamud.Plugin.Services;
using HandlerDelegate = Dalamud.Game.Command.IReadOnlyCommandInfo.HandlerDelegate;

using Ktisis.Core.Attributes;
using Ktisis.Editor.Context;
using Ktisis.Interface;
using Ktisis.Interface.Windows;
using Ktisis.Services.Game;

namespace Ktisis.Services.Plugin;

[Singleton]
public class CommandService : IDisposable {
    private readonly ICommandManager _cmd;
    private readonly IChatGui _chat;
    private readonly ContextManager _ctx;
    private readonly GuiManager _gui;
    private readonly GPoseService _gpose;
    private readonly ContextBuilder _builder;

    private readonly HashSet<string> _register = new();

    public CommandService(
        ICommandManager cmd,
        IChatGui chat,
        ContextManager ctx,
        GuiManager gui,
        GPoseService gpose,
        ContextBuilder builder
    ) {
        this._cmd = cmd;
        this._chat = chat;
        this._ctx = ctx;
        this._gui = gui;
        this._gpose = gpose;
        this._builder = builder;
    }

    // Handler registration

    public void RegisterHandlers() {
		this.Remove("/ktisis");
        this.BuildCommand("/ktisis", this.OnMainCommand)
            // .SetMessage(Ktisis.Locale.Translate("misc.command_desc"))
			.SetMessage("Toggle the main Ktisis window.")
			.Create();
    }

	public void RegisterLegacy() {
		this.BuildCommand("/ktisis", this.OnMainCommandLegacy)
			// .SetMessage(Ktisis.Locale.Translate("misc.command_desc"))
			.SetMessage("Toggle the main Ktisis window.")
			.Create();
	}

    private void Add(string name, CommandInfo info) {
        if (this._register.Add(name))
            this._cmd.AddHandler(name, info);
    }

	private void Remove(string name) {
		this._register.Remove(name);
		if (this._cmd.Commands.ContainsKey("/ktisis"))
			this._cmd.RemoveHandler(name);
	}

    private CommandFactory BuildCommand(string name, HandlerDelegate handler)
        => new(this, name, handler);

    // Command handlers

    internal bool OpenWorkspace(bool close) {
        if (close) {
            if (!this._gpose.IsGPosing) this._gpose.StopWorldEditing();
            else this._gui.Get<WorkspaceWindow>()?.Close();
            return true;
        }
        if (!this._gpose.IsGPosing && !this._gpose.IsWorldEditing && !this._gpose.TryStartWorldEditing())
            return false;
        if (this._ctx.Current == null) this._ctx.SetupEditor();
        var ctx = this._ctx.Current;
        if (ctx == null) return false;
        ctx.Plugin.Gui.Get<TrayIcon>()?.Close();
        ctx.Interface.ToggleWorkspaceWindow();
        return true;
    }

    private void OnMainCommand(string command, string arguments) {
        Ktisis.Log.Info("Main command used");

        if (!this._gpose.IsGPosing) {
            if (arguments.Trim().Equals("off", StringComparison.OrdinalIgnoreCase)) {
                this._gpose.StopWorldEditing();
                return;
            }
            if (!this._gpose.IsWorldEditing && !this._gpose.TryStartWorldEditing()) {
                this._chat.PrintError("无法打开普通场景工作区。请等地图加载完成，或通过 AAA 打开环境编辑器。");
                return;
            }
        }
        if (this._ctx.Current == null) {
            this._ctx.SetupEditor();
        }
        var ctx = this._ctx.Current;

        if (arguments.Contains("debug")) {
            Ktisis.Log.Info("Debug argument provided");
            ctx?.Interface.ToggleDebugWindow();
            return;
        }
		
		if (arguments.Contains("dump")) {
			Ktisis.Log.Info("Dumping log to clipboard");
			string clipboard = string.Empty;
			var events = Ktisis.Log.Logs.ToArray();
			foreach (var eventString in events.Where((e) => !e.Split('|').StartsWith(" Verbose"))) {
				clipboard += eventString;
			}
			ImGui.SetClipboardText(clipboard);
			var notif = new Notification() {
				Content = "Debug info copied to clipboard",
				Title = "[Info] Ktisis",
				Type = NotificationType.Info
			};
			Ktisis.Notification.AddNotification(notif);
			return;
		}

		ctx?.Plugin.Gui.Get<TrayIcon>()?.Close();
        ctx?.Interface.ToggleWorkspaceWindow();
    }

	private void OnMainCommandLegacy(string command, string arguments) {
		Ktisis.Log.Info("Main command used");
		this._chat.PrintError("Enter GPose to complete legacy config setup.");
	}

	// Disposal

	public void Dispose() {
		foreach (var cmdName in this._register)
			this._cmd.RemoveHandler(cmdName);
	}

	// Factory

	private class CommandFactory {
		private readonly CommandService _cmd;

		private readonly string Name;
		private readonly List<string> Alias = new();

		private readonly HandlerDelegate Handler;

		private bool ShowInHelp;
		private string HelpMessage = string.Empty;

		public CommandFactory(
			CommandService cmd,
			string name,
			HandlerDelegate handler
		) {
			this._cmd = cmd;
			this.Name = name;
			this.Handler = handler;
		}

		// Factory methods

		public CommandFactory SetMessage(string message) {
			this.ShowInHelp = true;
			this.HelpMessage = message;
			return this;
		}

		public CommandFactory AddAlias(string alias) {
			this.Alias.Add(alias);
			return this;
		}

		public CommandFactory AddAliases(params string[] aliases) {
			this.Alias.AddRange(aliases);
			return this;
		}

		public void Create() {
			this._cmd.Add(this.Name, this.BuildCommandInfo());
			this.Alias.ForEach(this.CreateAlias);
		}

		private void CreateAlias(string alias) {
			this._cmd.Add(alias, new CommandInfo(this.Handler) {
				ShowInHelp = false
			});
		}

		// CommandInfo

		private CommandInfo BuildCommandInfo() {
			var message = this.HelpMessage;
			if (this.HelpMessage != string.Empty && this.Alias.Count > 0) {
				var padding = new string(' ', this.Name.Length * 2);
				message += $"\n{padding} (Aliases: {string.Join(", ", this.Alias)})";
			}

			return new CommandInfo(this.Handler) {
				ShowInHelp = this.ShowInHelp,
				HelpMessage = message
			};
		}
	}
}
