using System;
using System.Linq;
using System.Numerics;
using Brio.Game.Actor.Appearance;
using Brio.Resources.Sheets;
using Brio.UI.Controls.Editors;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Objects.Enums;

namespace TimelineRecorder.Ui;
internal sealed partial class DirectorPropertiesPanel
{
    private readonly BrioAppearanceSearch appearanceSearch = new();
    private ModelCharaSearch? modelSearch;
    private (string? ActorId, int ModelId) modelInputSource;
    private int modelIdDraft;
    private BrioCharaMakeType.MenuCollection? customizeMenus;
    private (Races,Genders,Tribes)? customizeMenuKey;

    private void DrawAppearanceEditor()
    {
        SetActorFoldDefault(false);
        if(!UiLayout.Header(UiText.T("外观 / 换装 / 种族","Appearance / Equipment / Race", "外見・装備・種族")))return;
        if(ImGui.Button(UiText.T("添加关键帧","Add Keyframe", "キーフレームを追加")+"##race"))controller.AddActorRaceKeyframe();
        if(ImGui.IsItemHovered())ImGui.SetTooltip(UiText.T("在当前时间记录模型与种族捏脸参数；与此角色的动画 ID 同步播放。","Capture model/customize parameters at this time, played with this actor's animation IDs."));
        ImGui.SameLine();
        if(ImGui.SmallButton(UiText.T("重置","Reset", "リセット")+"##appearance"))controller.ResetActorAppearance();
        ImGui.SameLine();
        if(ImGui.SmallButton(UiText.T("读取当前","Read Current", "現在値を取得")+"##appearance"))controller.ReadActorAppearance();
        ImGui.SameLine();
        if(ImGui.SmallButton(UiText.T("重置动画","Reset Animation", "アニメーションをリセット")+"##appearance_animation"))
            controller.PausePlaybackAndResetAnimations();
        if(ImGui.IsItemHovered())
            ImGui.SetTooltip(UiText.T("换装或捏脸后释放动画锁定，恢复游戏原生动作。","Releases the animation lock after an appearance change so native animations play again."));
        ImGui.SameLine();
        if(ImGui.SmallButton(UiText.T("刷新模型","Reload Model", "モデルを再読み込み")+"##appearance_reload"))
        {
            controller.ReadActorAppearance();
            controller.ApplyManualAppearance(controller.ManualAppearance, AppearanceImportOptions.Customize);
        }
        if(ImGui.IsItemHovered())
            ImGui.SetTooltip(UiText.T("强制重建角色模型，用于模型未显示或消失后恢复。",
                "Rebuilds the actor model, useful when the model did not appear."));
        ImGui.SameLine();
        bool npcForPlayer = SceneObjectPickerPreferences.NpcAppearanceForPlayer;
        TimelineRecorder.Game.BrioActorAppearanceDriver.NpcPathForPlayers = npcForPlayer;
        if(ImGui.Checkbox(UiText.T("玩家用 NPC 路径","NPC path for players", "プレイヤーを NPC 経路で")+"##appearance_npc", ref npcForPlayer))
        {
            SceneObjectPickerPreferences.SetNpcAppearanceForPlayer(npcForPlayer);
            TimelineRecorder.Game.BrioActorAppearanceDriver.NpcPathForPlayers = npcForPlayer;
        }
        if(ImGui.IsItemHovered())
            ImGui.SetTooltip(UiText.T("玩家保留自己的模型，但重绘时临时按 NPC 路径构建，新增发型因此可以解析。",
                "The player keeps its own model but is rebuilt through the NPC path, so the added hair styles resolve."));
        if(!controller.TryGetActorAppearance(out var appearance)){ImGui.TextDisabled(UiText.T("当前角色外观不可读取。","Current actor appearance is unavailable."));return;}
        var inputSource = (controller.SelectedActorWorkspaceEntry?.Id, appearance.ModelCharaId);
        if (modelInputSource != inputSource)
        {
            modelInputSource = inputSource;
            modelIdDraft = appearance.ModelCharaId;
        }
        if(BrioAppearanceSearch.SearchButton("model_id")){modelSearch??=new("aaa_model_id_search");ImGui.OpenPopup("aaa_model_id_popup");}
        if(ImGui.BeginPopup("aaa_model_id_popup"))
        {
            modelSearch?.Draw();
            if(modelSearch?.SelectionChanged==true&&modelSearch.Selected is { } choice){controller.ApplyModelCatalogEntry(choice,modelSearch.CarryWeapons);ImGui.CloseCurrentPopup();}
            ImGui.EndPopup();
        }
        ImGui.SameLine();ImGui.SetNextItemWidth(Math.Max(60,ImGui.GetContentRegionAvail().X-75));
        ImGui.InputInt(UiText.T("模型 ID","Model ID"), ref modelIdDraft, 0, 0);
        if (ImGui.IsItemDeactivatedAfterEdit() && modelIdDraft != appearance.ModelCharaId)
        {
            int currentModel = appearance.ModelCharaId;
            appearance.ModelCharaId = modelIdDraft;
            if (!controller.ApplyManualAppearance(appearance, AppearanceImportOptions.Customize))
            {
                modelIdDraft = currentModel;
                appearance.ModelCharaId = currentModel;
            }
        }
        if(UiLayout.Tree(UiText.T("主副手显示","Weapon Visibility")))
        {
            bool main=!appearance.Runtime.IsMainHandHidden,off=!appearance.Runtime.IsOffHandHidden;
            if(controller.TryReadActorWeaponVisibility(out var flags)){main=!flags.MainHidden&&!flags.GlobalHidden;off=!flags.OffHidden&&!flags.GlobalHidden;}
            bool Toggle(string label,bool enabled)
            {
                ImGui.PushStyleColor(ImGuiCol.Button,enabled?new Vector4(.16f,.44f,.25f,1):new Vector4(.18f,.18f,.20f,1));
                bool clicked=ImGui.Button(label);ImGui.PopStyleColor();return clicked;
            }
            if(Toggle(UiText.T("全部","Both")+"##weapons",main||off))controller.SetActorWeaponVisibility(!(main||off),!(main||off));
            ImGui.SameLine();if(Toggle(UiText.T("主手","Main Hand")+"##visible",main))controller.SetActorWeaponVisibility(!main,null);
            ImGui.SameLine();if(Toggle(UiText.T("副手","Off Hand")+"##visible",off))controller.SetActorWeaponVisibility(null,!off);
            if(ImGui.SmallButton(UiText.T("读取当前","Read Current", "現在値を取得")+"##weapon_visibility"))controller.ReadActorAppearance();
            ImGui.TreePop();
        }
        if(appearance.ModelCharaId==0)
        {
            DrawDataPathSelector();
            if(BrioCustomizeParameters.DrawRaceSelector(ref appearance.Customize))controller.ApplyManualAppearance(appearance,AppearanceImportOptions.Customize);
            if(UiLayout.Tree(UiText.T("捏脸参数","Customize Parameters")))
            {
                DrawNativeCustomizeMenus(ref appearance);
                if(TimelineRecorder.Game.EvercoldCharacterCatalog.HairRegistered &&
                    !TimelineRecorder.Game.EvercoldCharacterCatalog.HairResourcesAvailable(Brio.Resources.GameDataProvider.Instance))
                    ImGui.TextDisabled(UiText.T("Evercold 8.0 发型资源未安装：客户端缺少 h0196–h0198 模型与对应捏脸行，选中这些 ID 会回落到默认发型。",
                        "Evercold 8.0 hair is not installed: the client lacks the h0196-h0198 models and customize rows, so these IDs fall back to the default hair."));
                ImGui.TreePop();
            }
        }
        if(UiLayout.Tree(UiText.T("装备参数","Equipment Parameters")))
        {
            ushort dataPath = appearance.ModelCharaId == 0 && controller.TryReadActorDataPath(out var path) ? path.Path : (ushort)0;
            DrawEquipmentParameters(ref appearance, dataPath);ImGui.TreePop();
        }
        ImGui.TextWrapped(controller.AppearanceStatus);
    }
    private void DrawDataPathSelector()
    {
        bool ready=controller.TryReadActorDataPath(out var current);
        string Label(TimelineRecorder.Game.DataPaths path)
        {
            string name=path.ToString();string[] parts={"Midlander","Highlander","Elezen","Miqote","Roegadyn","Lalafell","AuRa","Hrothgar","Viera","Padjal"};
            string[] cn={"中原之民","高地之民","精灵族","猫魅族","鲁加族","拉拉菲尔族","敖龙族","硌狮族","维埃拉族","角尊"};
            for(int i=0;i<parts.Length;i++)if(name.StartsWith(parts[i]))return UiText.T(cn[i]+(name.Contains("Feminine")?" 女性":" 男性")+(name.EndsWith("NPC")?" NPC":""),name)+$" (c{(short)path:0000})";
            return name;
        }
        if(ImGui.BeginCombo(UiText.T("数据路径","Data Path"),ready?Label((TimelineRecorder.Game.DataPaths)(short)current.Path):UiText.T("模型尚未就绪","Model not ready")))
        {
            foreach(var path in Enum.GetValues<TimelineRecorder.Game.DataPaths>())
                if(ImGui.Selectable(Label(path),ready&&(ushort)path==current.Path))controller.SetActorDataPath((ushort)path);
            ImGui.EndCombo();
        }
    }
    private unsafe void DrawNativeCustomizeMenus(ref ActorAppearance appearance)
    {
        try
        {
            var key=(appearance.Customize.Race,appearance.Customize.Gender,appearance.Customize.Tribe);
            if(customizeMenus==null||customizeMenuKey!=key){customizeMenus=BrioCharaMakeType.BuildMenus(appearance);customizeMenuKey=key;}
            // Menu titles and parameter indices come from the original Brio sheet
            // reader; retain exact byte flags and allow direct numeric precision.
            ushort dataPath = controller.TryReadActorDataPath(out var path) ? path.Path : (ushort)0;
            fixed(byte* data=appearance.Customize.Data)
            foreach(var menu in customizeMenus.Menus.GroupBy(m=>m.CustomizeIndex).Select(g=>g.First()))
            {
                int index=(int)menu.CustomizeIndex;
                if(index<3||index==4||index>=ActorCustomize.Count)continue;
                int value=data[index];
                bool changed=BrioAppearanceSearch.DrawCustomize("customize_search_"+index,ref appearance.Customize,menu,dataPath);
                ImGui.SameLine();
                ImGui.SetNextItemWidth(Math.Max(70,ImGui.GetContentRegionAvail().X-ImGui.CalcTextSize(menu.Title).X-ImGui.GetStyle().ItemInnerSpacing.X));
                if(ImGui.DragInt(menu.Title+"##customize_"+index,ref value,1,0,255))
                {data[index]=(byte)Math.Clamp(value,0,255);changed=true;}
                if(changed)controller.ApplyManualAppearance(appearance,AppearanceImportOptions.Customize);
            }
        }
        catch(Exception error){ImGui.TextWrapped(UiText.T("原生捏脸菜单读取失败：","Could not read native customize menus: ")+error.Message);}
    }
    private unsafe void DrawEquipmentParameters(ref ActorAppearance appearance, ushort dataPath)
    {
        DrawWeaponParameter(ref appearance,true);DrawWeaponParameter(ref appearance,false);
        string[] cn={"头部","身体","手部","腿部","脚部","耳部","颈部","腕部","右指","左指"};
        string[] en={"Head","Body","Hands","Legs","Feet","Ears","Neck","Wrists","Right Ring","Left Ring"};
        fixed(byte* data=appearance.Equipment.Data)
        for(int i=0;i<cn.Length;i++)
        {
            var slot=(FFXIVClientStructs.FFXIV.Client.Game.Character.EquipmentModelId*)(data+i*8);
            int id=slot->Id,variant=slot->Variant,dye=slot->Stain0,dye2=slot->Stain1;
            ImGui.PushID("appearance_equipment_"+i);
            var choice = appearanceSearch.DrawGear("search", (ActorEquipSlot)(1 << (i + 3)), slot->Value, dataPath);
            bool changed = choice != null;
            if (choice != null) {slot->Value=(uint)choice.ModelId;slot->Stain0=(byte)dye;slot->Stain1=(byte)dye2;id=slot->Id;variant=slot->Variant;}
            ImGui.SameLine();ImGui.SetNextItemWidth(Math.Max(70,ImGui.GetContentRegionAvail().X-ImGui.CalcTextSize(UiText.T(cn[i],en[i])).X-8));
            changed|=ImGui.InputInt(UiText.T(cn[i],en[i]),ref id,0,0,default,ImGuiInputTextFlags.EnterReturnsTrue);
            ImGui.SetNextItemWidth(65);changed|=ImGui.InputInt("V",ref variant,0,0);ImGui.SameLine();
            ImGui.SetNextItemWidth(65);changed|=ImGui.InputInt("D1",ref dye,0,0);ImGui.SameLine();
            ImGui.SetNextItemWidth(65);changed|=ImGui.InputInt("D2",ref dye2,0,0);
            if(changed){slot->Id=(ushort)Math.Clamp(id,0,65535);slot->Variant=(byte)Math.Clamp(variant,0,255);slot->Stain0=(byte)Math.Clamp(dye,0,255);slot->Stain1=(byte)Math.Clamp(dye2,0,255);controller.ApplyManualAppearance(appearance,AppearanceImportOptions.Equipment);}
            ImGui.PopID();
        }
    }
    private void DrawWeaponParameter(ref ActorAppearance appearance,bool main)
    {
        var weapon=main?appearance.Weapons.MainHand:appearance.Weapons.OffHand;
        int dye = weapon.Stain0, dye2 = weapon.Stain1;
        ImGui.PushID(main ? "main_weapon" : "off_weapon");
        var choice = appearanceSearch.DrawGear("search", main ? ActorEquipSlot.MainHand : ActorEquipSlot.OffHand, weapon.Value);
        bool changed = choice != null;
        if (choice != null) weapon.Value = choice.ModelId;
        int id=weapon.Id,type=weapon.Type,variant=weapon.Variant;
        ImGui.SameLine();ImGui.SetNextItemWidth(Math.Max(70,ImGui.GetContentRegionAvail().X-65));
        changed|=ImGui.InputInt(UiText.T(main?"主手":"副手",main?"Main Hand":"Off Hand"),ref id,0,0,default,ImGuiInputTextFlags.EnterReturnsTrue);
        ImGui.SetNextItemWidth(65);changed|=ImGui.InputInt("T",ref type,0,0);ImGui.SameLine();
        ImGui.SetNextItemWidth(65);changed|=ImGui.InputInt("V",ref variant,0,0);
        ImGui.SetNextItemWidth(65);changed|=ImGui.InputInt("D1",ref dye,0,0);ImGui.SameLine();
        ImGui.SetNextItemWidth(65);changed|=ImGui.InputInt("D2",ref dye2,0,0);
        if (changed)
        {
            weapon.Id = (ushort)Math.Clamp(id, 0, 65535);
            weapon.Type = (ushort)Math.Clamp(type, 0, 65535);
            weapon.Variant = (byte)Math.Clamp(variant, 0, 255);
            weapon.Stain0 = (byte)Math.Clamp(dye, 0, 255);
            weapon.Stain1 = (byte)Math.Clamp(dye2, 0, 255);
            if (controller.ApplyManualWeapon(main, weapon, choice) && controller.TryGetActorAppearance(out var updated))
                appearance = updated;
        }
        ImGui.PopID();
    }
}
