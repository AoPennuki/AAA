using System;

using Ktisis.Editor.Actions;
using Ktisis.Editor.Animation.Types;
using Ktisis.Editor.Camera;
using Ktisis.Editor.Characters.Types;
using Ktisis.Editor.Context.Types;
using Ktisis.Editor.Posing.Types;
using Ktisis.Editor.Selection;
using Ktisis.Editor.Transforms.Types;
using Ktisis.Interface.Editor.Types;
using Ktisis.Interface.Windows.Editors;
using Ktisis.Interop.Hooking;
using Ktisis.Scene.Types;

namespace Ktisis.Editor;

public class EditorState : IDisposable {
	private readonly IEditorContext _context;
	private readonly HookScope _scope;
	
	public bool IsValid => this.IsInit && (this._context.IsGPosing || this._context.IsWorldEditing || this._context.IsEnvironmentOnly) && !this.IsDisposing;
	
	public required IActionManager Actions { get; init; }
	public required IAnimationManager Animation { get; init; }
	public required ICameraManager Cameras { get; init; }
	public required ICharacterManager Characters { get; init; }
	public required IEditorInterface Interface { get; init; }
	public required IPosingManager Posing { get; init; }
	public required ISceneManager Scene { get; init; }
	public required ISelectManager Selection { get; init; }
	public required ITransformHandler Transform { get; init; }
    
	public EditorState(
		IEditorContext context,
		HookScope scope
	) {
		this._context = context;
		this._scope = scope;
	}
	
	// Initialization
	
	private bool IsInit;

	public void Initialize() {
		try {
			this.IsInit = true;
			if (this._context.IsEnvironmentOnly) {
				this.Scene.Initialize();
				return;
			}
			if (!this._context.IsCheckedWorldEditing) {
				this.Actions.Initialize();
				this.Animation.Initialize();
				this.Characters.Initialize();
			}
			this.Cameras.Initialize();
			this.Posing.Initialize();
			this.Scene.Initialize();
		} catch {
			this.Dispose();
			throw;
		}

		try {
			this.Interface.Prepare();
		} catch (Exception err) {
			Ktisis.Log.Error($"Error preparing interface:\n{err}");
		}
	}
	
	// Update handler

	public void Update() {
		if (this._context.IsEnvironmentOnly) {
			this.Scene.Update();
			return;
		}
		this.Posing.Update();
		this.Scene.Update();
		this.Selection.Update();
	}
	
	// Disposal

	private bool IsDisposing;

	public void Dispose() {
		this.IsDisposing = true;
		if (this._context.Plugin.Gui.Get<EnvWindow>() is { } environment)
			this._context.Plugin.Gui.Remove(environment);
		this._scope.Dispose();
		this.Scene.Dispose();
		if (!this._context.IsEnvironmentOnly) {
			this.Posing.Dispose();
			this.Cameras.Dispose();
		}
		GC.SuppressFinalize(this);
	}
}
