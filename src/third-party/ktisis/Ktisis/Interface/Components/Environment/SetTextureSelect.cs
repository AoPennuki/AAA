using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;

using Dalamud.Interface.Textures;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Plugin.Services;
using Dalamud.Bindings.ImGui;

using Ktisis.Core.Attributes;

namespace Ktisis.Interface.Components.Environment;

[Transient]
public class SetTextureSelect {
	public delegate string ResolvePathHandler(uint id);
	
	private readonly ITextureProvider _texture;
	private readonly IDataManager _data;
	
	public SetTextureSelect(
		ITextureProvider texture,
		IDataManager data
	) {
		this._texture = texture;
		this._data = data;
	}

	public bool Draw(
		string name,
		ref uint value,
		ResolvePathHandler resolve
	) {
		using var _id = ImRaii.PushId($"##TexSelect_{name}");
		
		var result = false;
		
		var img = value > 0 && this.IsAvailable(value, resolve) ? this._texture.GetFromGame(resolve(value)) : null;
		if (this.DrawButton(value, img, ButtonSize))
			this.OpenPopup(name, resolve);
		result |= this.DrawPopup(name, ref value);

		ImGui.SameLine();

		using var _group = ImRaii.Group();
		ImGui.Text(name);
		ImGui.SetNextItemWidth(Math.Max(1, ImGui.GetContentRegionAvail().X));
		uint requested = value;
		if (Widgets.InputUInt.Draw($"##{name}", ref requested) &&
			this.TryResolveSelection(value, requested, resolve, out uint selected)) {
			value = selected;
			result = true;
		}
		return result;
	}

	private readonly System.Collections.Concurrent.ConcurrentDictionary<uint, bool> _availability = new();

	private bool IsAvailable(uint value, ResolvePathHandler resolve) => value == 0 ||
		value <= 999 && this._availability.GetOrAdd(value, id => this._data.FileExists(resolve(id)));

	private bool TryResolveSelection(uint current, uint requested, ResolvePathHandler resolve, out uint selected) {
		selected = current;
		if (requested > 999 || requested == current) return false;
		if (this.IsAvailable(requested, resolve)) { selected = requested; return true; }
		long step = (long)requested - current;
		if (Math.Abs(step) != 1) return false;
		for (long id = requested + step; id is >= 0 and <= 999; id += step) {
			if (!this.IsAvailable((uint)id, resolve)) continue;
			selected = (uint)id;
			return true;
		}
		return false;
	}
	
	// Buttons

	private readonly static Vector2 ButtonSize = new(48, 48);
	private readonly static Vector2 OptionSize = new(64, 64);

	private bool DrawButton(uint value, ISharedImmediateTexture? image, Vector2 size) {
		using var _id = ImRaii.PushId((int)value);
		using var _col0 = ImRaii.PushColor(ImGuiCol.Button, 0);
		using var _col1 = ImRaii.PushColor(ImGuiCol.ButtonHovered, 0x6C3A3A3A);
		using var _col2 = ImRaii.PushColor(ImGuiCol.ButtonActive, 0x9C3A3A3A);
		using var _pad = ImRaii.PushStyle(ImGuiStyleVar.FramePadding, Vector2.Zero);
		if (image == null || !image.TryGetWrap(out var wrap, out _))
			return ImGui.Button($"{value:D3}", size);
		return ImGui.ImageButton(wrap.Handle, size);
	}
	
	// Popup

	private bool _opening;
	private OptionsPopupResource? Options;
	
	private void OpenPopup(string name, ResolvePathHandler resolve) {
		this.Options?.Dispose();
		this.Options = null;

		this.Options = new OptionsPopupResource();
		this.Options.Load(this._texture, resolve, id => this.IsAvailable(id, resolve));
		
		ImGui.OpenPopup($"{name}_Popup");
		this._opening = true;
	}

	private bool DrawPopup(string name, ref uint value) {
		if (this.Options == null) return false;

		const int maxColumns = 6;
		const int maxRows = 4;

		var style = ImGui.GetStyle();
		ImGui.SetNextWindowSizeConstraints(Vector2.Zero, new Vector2(
			(OptionSize.X + style.ItemSpacing.X) * maxColumns + style.ItemInnerSpacing.X + style.ScrollbarSize,
			(OptionSize.Y + style.ItemSpacing.Y) * maxRows + style.WindowPadding.Y
		));
		using var _popup = ImRaii.Popup($"{name}_Popup", ImGuiWindowFlags.AlwaysAutoResize);
		if (!_popup.Success) {
			if (this._opening) return false;
			this.Options?.Dispose();
			this.Options = null;
			return false;
		}

		this._opening = false;
		
		var i = 0;
		var result = false;
		foreach (var option in this.Options.Get()) {
			if (i++ % 6 != 0 && i > 1) ImGui.SameLine();
			if (this.DrawButton(option.Value, option.Texture, OptionSize)) {
				value = option.Value;
				result = true;
				ImGui.CloseCurrentPopup();
			}
		}
        
		return result;
	}
	
	// Texture options

	private class OptionsPopupResource : IDisposable {
		private readonly CancellationTokenSource Source = new();
		private readonly List<Option> List = new();

		public IEnumerable<Option> Get() {
			IEnumerable<Option> result;
			lock (this.List)
				result = this.List.ToList();
			return result;
		}

		public void Load(
			ITextureProvider tex,
			ResolvePathHandler resolve,
			Func<uint, bool> isAvailable
		) {
			var values = Enumerable.Range(0, 1000)
				.Select(i => (uint)i)
				.Where(isAvailable)
				.Select(i => {
					return new Option {
						Value = i,
						Texture = i == 0 ? null : tex.GetFromGame(resolve(i))
					};
				});
			
			this.LoadAsync(values, this.Source.Token).ContinueWith(task => {
				if (task.Exception != null)
					Ktisis.Log.Error(task.Exception.ToString());
			});
		}

		private async Task LoadAsync(
			IEnumerable<Option> values,
			CancellationToken token
		) {
			await Task.Yield();
			
			// IDalamudTextureWrap is blocking regardless of thread, so just stagger the rate they're loaded at.
			var t = new Stopwatch();
			t.Start();
			foreach (var chunk in values.Chunk(5)) {
				var time = t.Elapsed.TotalMilliseconds;
				lock (this.List) {
					if (token.IsCancellationRequested) break;
					this.List.AddRange(chunk);
				}
				await Task.Delay(Math.Min((int)time, 100), token);
				t.Restart();
			}
			token.ThrowIfCancellationRequested();
		}

		public void Dispose() {
			lock (this.List) {
				this.Source.Cancel();
				this.List.Clear();
			}
			this.Source.Dispose();
		}
	}

	private class Option {
		public required uint Value;
		public required ISharedImmediateTexture? Texture;
	}
}
