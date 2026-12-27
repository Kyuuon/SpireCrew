using System.Runtime.CompilerServices;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Powers;
using MegaCrit.Sts2.Core.Hooks;
using MegaCrit.Sts2.Core.HoverTips;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.HoverTips;
using MegaCrit.Sts2.Core.Nodes.Multiplayer;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;
using MegaCrit.Sts2.Core.Nodes.Screens.Overlays;
using MegaCrit.Sts2.Core.Runs;

namespace SpireCrew;

internal static partial class CrewPanel
{
    internal static bool Expanded;
    internal static Vector2? TeamPointer;
    private static bool teamVisible;
    private static readonly ConditionalWeakTable<NMultiplayerPlayerState,TeamRow> TeamRows=new();
    private static readonly ConditionalWeakTable<PowerModel,object> SharedPowers=new();

    // Aura effects can live on the caster. Mark only a buff with an observed co-op source.
    [HarmonyPrefix,HarmonyPatch(typeof(Hook),nameof(Hook.AfterPowerAmountChanged))]
    private static void NoteSource(PowerModel power,decimal amount,CardModel? cardSource)
    {
        if (amount>0 && power.Owner?.Player!=null && power.TypeForCurrentAmount==PowerType.Buff &&
            cardSource!=null && (cardSource.TargetType is TargetType.AllAllies or TargetType.AnyAlly ||
                                cardSource.MultiplayerConstraint==CardMultiplayerConstraint.MultiplayerOnly))
            SharedPowers.GetOrCreateValue(power);
    }

    private static void UpdateTeamHud()
    {
        bool visible=!Hidden && Prefs.TeamStatus;
        if (!visible && !teamVisible) return;
        if (NRun.Instance?.GlobalUi?.MultiplayerPlayerContainer is not {} roster ||
            RunManager.Instance.DebugOnlyGetState() is not { Players.Count:>1 }) return;
        bool map=visible && !RunManager.Instance.IsChangingRooms && NMapScreen.Instance is { IsOpen:true, IsTraveling:false };
        bool combat=visible && !map && CombatManager.Instance.IsInProgress;
        teamVisible=visible;
        foreach (var row in roster.GetChildren().OfType<NMultiplayerPlayerState>())
        {
            if (!row.IsNodeReady() || row.Player==null) continue;
            if (!visible && !TeamRows.TryGetValue(row,out _)) continue;
            var strip=TeamRows.GetValue(row,static r=>new TeamRow(r));
            strip.Update(visible,combat && row.Player.Creature.IsAlive,map ? RoomBots.ConfirmedDestination(row.Player) : null);
        }
    }

    private static string Place(MapPoint point) => $"第{point.coord.col+1}列 · "+(point.PointType switch {
        MapPointType.Shop=>"商店", MapPointType.RestSite=>"营火", MapPointType.Treasure=>"宝箱",
        MapPointType.Monster=>"战斗", MapPointType.Elite=>"精英", MapPointType.Boss=>"首领",
        MapPointType.Ancient=>"先古之民", _=>"未知"
    });

    // Use the native row's transform and lifetime. All our children ignore clicks.
    private sealed class TeamRow
    {
        private readonly NMultiplayerPlayerState row;
        private readonly Control[] stats;
        private readonly HBoxContainer icons;
        private readonly Label? name;
        private readonly Label vote;
        private Color? tint;
        private readonly record struct Entry(AbstractModel Model,string Caption,Color Ink,bool Shared=false);
        private readonly List<Entry> shown=[], next=[];
        private Control? hovering;
        private int iconLimit;
        private const int Size=34;

        public TeamRow(NMultiplayerPlayerState owner)
        {
            row=owner;
            stats=owner.GetNodeOrNull<HBoxContainer>("TopInfoContainer")?.GetChildren().OfType<Control>().ToArray() ?? [];
            name=row.GetNodeOrNull<Label>("%NameplateLabel");
            icons=Row(row,3);
            icons.Name="CrewPowers";
            icons.MouseFilter=Control.MouseFilterEnum.Ignore;
            vote=Text(row,"",Amber,19);
            vote.Name="CrewVote";
            vote.AddThemeFontOverride("font",regular);
            vote.AddThemeStyleboxOverride("normal",Wash("101a22db",6,1,4));
            CrewColors.Outline(vote);
            // Use the space above and below each small icon on a scaled roster.
            float zoom=Math.Clamp(1 / row.GetParent<Control>().Scale.X,1,1.5f);
            icons.Scale=vote.Scale=Vector2.One*zoom;
            row.TreeExiting+=ClearTip;
        }

        public void Update(bool active,bool combat,MapPoint? destination)
        {
            var player=row.Player;
            Color? color=active ? CrewColors.Name(CrewColors.Slot(player.NetId)) : null;
            if (name!=null && tint!=color)
            {
                if (color is {} c) name.AddThemeColorOverride("font_color",c);
                else name.RemoveThemeColorOverride("font_color");
                tint=color;
            }
            vote.Visible=destination!=null;
            next.Clear();
            if (combat)
            {
                foreach (var power in player.Creature.Powers)
                {
                    if (!power.IsVisible) continue;
                    bool shared=SharedPowers.TryGetValue(power,out _);
                    var entry=new Entry(power,power.StackType==PowerStackType.Counter ? power.DisplayAmount.ToString() : "",
                        power.AmountLabelColor,shared);
                    if (shared) next.Insert(0,entry);
                    else next.Add(entry);
                }
                if (Expanded && player.PlayerCombatState is {} state)
                    foreach (var card in state.Hand.Cards)
                        next.Add(new(card,card.EnergyCost.CostsX ? "X" : card.EnergyCost.GetAmountToSpend().ToString(),Ink));
            }
            icons.Visible=next.Count>0;
            int limit=Expanded ? 20 : 6;
            if (!shown.SequenceEqual(next) || iconLimit!=limit && next.Count>6) Rebuild(limit);
            if (destination==null && !icons.Visible) return;
            // The native name and resource counters can grow past the selection hitbox.
            float right=row.Hitbox.GetGlobalRect().End.X;
            foreach (var item in stats)
                if (GodotObject.IsInstanceValid(item) && item.Visible)
                    right=Math.Max(right,item.GetGlobalRect().End.X);
            float x=(row.GetGlobalTransform().AffineInverse()*new Vector2(right,row.GlobalPosition.Y)).X+12;
            if (destination!=null)
            {
                vote.Text=Place(destination);
                vote.Position=new(x,(row.Size.Y-vote.Size.Y*vote.Scale.Y)/2);
            }
            if (icons.Visible)
            {
                icons.Position=new(x,Math.Max(0,(row.Size.Y-Size*icons.Scale.Y)/2));
                UpdateTip();
            }
        }

        private void Rebuild(int limit)
        {
            iconLimit=limit;
            ClearTip();
            foreach (var child in icons.GetChildren()) { icons.RemoveChild(child); child.QueueFree(); }
            shown.Clear();
            shown.AddRange(next);
            int count=shown.Count>limit ? limit-1 : shown.Count;
            for (int i=0;i<count;i++)
            {
                var entry=shown[i];
                try
                {
                    var texture=entry.Model is CardModel card ? card.Portrait : ((PowerModel)entry.Model).Icon;
                    Icon(texture,entry.Caption,entry.Ink,entry.Shared,entry.Model is CardModel);
                }
                catch (Exception ex)
                {
                    SpireCrewMod.Warn("队伍状态 "+entry.Model.Id.Entry,ex);
                    Icon(null,"?",Ink,false,false);
                }
            }
            if (count<shown.Count) Icon(null,$"+{shown.Count-count}",Ink,false,false);
            icons.ResetSize();
        }

        private void Icon(Texture2D? texture,string caption,Color ink,bool shared,bool card)
        {
            var box=Add(icons,new Control {CustomMinimumSize=new(card ? 42 : Size,Size),MouseFilter=Control.MouseFilterEnum.Ignore});
            if (texture!=null)
                Add(box,new TextureRect { ExpandMode=TextureRect.ExpandModeEnum.IgnoreSize,
                    StretchMode=TextureRect.StretchModeEnum.KeepAspectCentered,Texture=texture,
                    Size=box.CustomMinimumSize,MouseFilter=Control.MouseFilterEnum.Ignore });
            if (shared) box.Draw+=()=>box.DrawColoredPolygon([new(17,-5),new(22,0),new(17,5),new(12,0)],Amber);
            if (caption=="") return;
            var label=Text(box,caption,ink,caption.Length>3 ? 14 : 18);
            label.AddThemeFontOverride("font",titleFont);
            label.AddThemeConstantOverride("outline_size",5);
            label.AddThemeColorOverride("font_outline_color",Colors.Black);
            label.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
            label.HorizontalAlignment=texture==null ? HorizontalAlignment.Center : HorizontalAlignment.Right;
            label.VerticalAlignment=texture==null ? VerticalAlignment.Center : VerticalAlignment.Bottom;
        }

        private void ClearTip()
        {
            if (hovering!=null) NHoverTipSet.Remove(hovering);
            hovering=null;
        }

        private static IEnumerable<IHoverTip> Tips(Entry item) => item.Model is PowerModel power
            ? power.HoverTips : HoverTipFactory.FromCardWithCardHoverTips((CardModel)item.Model);

        private void UpdateTip()
        {
            Control? target=null;
            if (TeamPointer is {} pointer && icons.IsVisibleInTree() &&
                NOverlayStack.Instance?.ScreenCount is not >0 && !panel.Visible)
            {
                var mouse=icons.GetGlobalTransformWithCanvas().AffineInverse()*pointer;
                if (new Rect2(Vector2.Zero,icons.Size).HasPoint(mouse))
                    target=icons.GetChildren().OfType<Control>().FirstOrDefault(c=>c.GetRect().HasPoint(mouse));
            }
            if (target==hovering) return;
            ClearTip();
            if (target==null) return;
            int index=target.GetIndex();
            try
            {
                var tips=index==icons.GetChildCount()-1 && shown.Count>index+1
                    ? shown.Skip(index).SelectMany(Tips) : Tips(shown[index]);
                NHoverTipSet.CreateAndShow(target,tips,HoverTip.GetHoverTipAlignment(target));
                hovering=target;
            }
            catch (Exception ex) { SpireCrewMod.Warn("队伍状态说明",ex); }
        }
    }
}
