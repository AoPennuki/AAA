using System;
using Dalamud.Game.ClientState.Conditions;

using Dalamud.Game.ClientState.Objects;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin.Services;

using Ktisis.Common.Extensions;
using Ktisis.Core.Attributes;
using Ktisis.Editor.Posing;
using Ktisis.Events;

namespace Ktisis.Services.Game;

public delegate void GPoseStateHandler(GPoseService sender, bool state);

[Singleton]
public class GPoseService : IDisposable {
	private readonly IClientState _clientState;
	private readonly IFramework _framework;
	private readonly ITargetManager _targets;
	private readonly ICondition _conditions;
	private readonly IObjectTable _objects;
	private readonly ISigScanner _scanner;
	
	private readonly Event<Action> _updateEvent;
	public event Action Update {
		add => this._updateEvent.Add(value);
		remove => this._updateEvent.Remove(value);
	}

	private readonly Event<Action<GPoseService, bool>> _gposeEvent;
	public event GPoseStateHandler StateChanged {
		add => this._gposeEvent.Add(value.Invoke);
		remove => this._gposeEvent.Remove(value.Invoke);
	}
	
	private bool _isActive;
	private bool _wasGPosing;
	private bool _wasEnvironmentOnly;
	private bool _localKawari;
	private (uint Territory, uint Map)? _world;
	private (uint Territory, uint Map)? _environmentWorld;
	private long _checkConnectionAt;

	public bool IsGPosing => this._clientState.IsGPosing;

	public bool IsWorldEditing => this._world.HasValue && !this.IsGPosing;
	internal bool IsEnvironmentOnly => this._environmentWorld.HasValue && !this.IsGPosing && !this.IsWorldEditing;
	internal bool IsCheckedWorldEditing => this.IsWorldEditing && !this._localKawari;
	public IGameObject? GPoseTarget => this.IsWorldEditing
		? this._targets.Target as ICharacter ?? this._objects.LocalPlayer
		: this._targets.GPoseTarget;

	internal void TargetActor(IGameObject actor) {
		if (!actor.IsValid()) return;
		if (this.IsWorldEditing) this._targets.Target = actor;
		else if (this.IsGPosing) actor.SetGPoseTarget();
	}
	
	public GPoseService(
		IClientState clientState,
		IFramework framework,
		ITargetManager targets,
		ICondition conditions,
		IObjectTable objects,
		ISigScanner scanner,
		Event<Action> updateEvent,
		Event<Action<GPoseService, bool>> gposeEvent
	) {
		this._clientState = clientState;
		this._framework = framework;
		this._targets = targets;
		this._conditions = conditions;
		this._objects = objects;
		this._scanner = scanner;
		this._updateEvent = updateEvent;
		this._gposeEvent = gposeEvent;
	}

	private bool _isSubscribed;

	public void Subscribe() {
		if (this._isSubscribed) return;
		this._framework.Update += this.OnFrameworkUpdate;
		this._isSubscribed = true;
	}

	public void Reset() {
		this._isActive = false;
		this._world = null;
		this._environmentWorld = null;
	}

	internal bool TryStartEnvironmentEditing() {
		if (!this.CanEditWorld()) return false;
		if (!this.IsGPosing && !this.IsWorldEditing) {
			this._environmentWorld = (this._clientState.TerritoryType, this._clientState.MapId);
			this.UpdateSession();
		}
		return true;
	}

	internal bool TryStartWorldEditing() {
		if (!this.CanEditWorld()) return false;
		this._localKawari = KawariClient.IsConnected();
		if (!this._localKawari && !PosingModule.HasCompatibleWorldPoseHooks(this._scanner)) return false;
		this._world = (this._clientState.TerritoryType, this._clientState.MapId);
		this._checkConnectionAt = System.Environment.TickCount64 + 1000;
		this.UpdateSession();
		return this.IsWorldEditing;
	}

	internal void StopWorldEditing() {
		this._world = null;
		this._environmentWorld = null;
		this.UpdateSession();
	}

	private bool CanEditWorld() => this._clientState.IsLoggedIn && this._objects.LocalPlayer is not null &&
		!this._conditions[ConditionFlag.BetweenAreas] && !this._conditions[ConditionFlag.BetweenAreas51];

	private void OnFrameworkUpdate(IFramework sender) {
		if (this._environmentWorld is { } environment && (this.IsGPosing || !this.CanEditWorld() ||
			environment != (this._clientState.TerritoryType, this._clientState.MapId))) this._environmentWorld = null;
		if (this._world is { } world && (this.IsGPosing || !this.CanEditWorld() ||
			world != (this._clientState.TerritoryType, this._clientState.MapId))) this._world = null;
		if (this.IsWorldEditing && this._localKawari && System.Environment.TickCount64 >= this._checkConnectionAt) {
			if (!KawariClient.IsConnected()) this._world = null;
			this._checkConnectionAt = System.Environment.TickCount64 + 1000;
		}
		this.UpdateSession();
		if (this._isActive) this._updateEvent.Invoke();
	}

	private void UpdateSession() {
		var gposing = this.IsGPosing;
		var environmentOnly = this.IsEnvironmentOnly;
		var state = gposing || this.IsWorldEditing || environmentOnly;
		if (this._isActive && state && (this._wasGPosing != gposing || this._wasEnvironmentOnly != environmentOnly)) {
			this._isActive = false;
			this._gposeEvent.Invoke(this, false);
		}
		this._wasGPosing = gposing;
		this._wasEnvironmentOnly = environmentOnly;
		if (this._isActive != state) {
			this._isActive = state;
			Ktisis.Log.Info($"Editor session active: {state}, GPose: {gposing}");
			this._gposeEvent.Invoke(this, state);
		}
	}

	public void Dispose() {
		this._framework.Update -= this.OnFrameworkUpdate;
		this._isSubscribed = false;
	}
}
