using Godot;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Powers;
using MegaCrit.Sts2.Core.HoverTips;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.HoverTips;
using MegaCrit.Sts2.Core.Nodes.Multiplayer;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;
using MegaCrit.Sts2.Core.Runs;

namespace SpireCrew;

internal static partial class CrewPanel
{
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<NMultiplayerPlayerState,Strip> Strips=new();
    private static void UpdateTeamHud()
    {
        if (NRun.Instance?.GlobalUi?.MultiplayerPlayerContainer is not {} roster ||
            RunManager.Instance.DebugOnlyGetState() is not { Players.Count:>1 } run) return;
        bool map=NMapScreen.Instance is { IsOpen:true };
        var fight=CombatManager.Instance.IsInProgress ? CombatManager.Instance.DebugOnlyGetState() : null;
        foreach (var row in roster.GetChildren().OfType<NMultiplayerPlayerState>())
        {
            if (!row.IsNodeReady() || row.Player==null) continue;
            var strip=Strips.GetValue(row,r=>new Strip(r));
            var vote=!Hidden && map && RoomBots.Confirmed(row.Player) is {} v ? run.Map.GetPoint(v.coord) : null;
            strip.Update(!Hidden && !map && fight!=null && Prefs.ShowPowers && row.Player.Creature.IsAlive,vote);
        }
        if (fight==null || NCombatRoom.Instance is not {} room) return;
        foreach (var enemy in fight.Enemies)
        {
            if (room.GetCreatureNode(enemy) is not {Hitbox:{} hit} node) continue;
            var mark=node.GetNodeOrNull<Label>("CrewMark");
            if (mark==null)
            {
                mark=Text(node,CombatBots.Mark(enemy),Amber,22);
                mark.Name="CrewMark";
                mark.AddThemeFontOverride("font",titleFont);
                var badge=Wash("111d22eb",5,0,16);
                badge.SetBorderWidthAll(2);
                badge.BorderColor=Amber;
                mark.AddThemeStyleboxOverride("normal",badge);
                mark.CustomMinimumSize=new(34,34);
                mark.HorizontalAlignment=HorizontalAlignment.Center;
                mark.VerticalAlignment=VerticalAlignment.Center;
                mark.AddThemeConstantOverride("outline_size",3);
                mark.AddThemeColorOverride("font_outline_color",TextOutline);
            }
            mark.Visible=!Hidden && !map && enemy.IsAlive && fight.Enemies.Count(c=>c.IsAlive)>1;
            mark.Position=node.GetGlobalTransform().AffineInverse()*hit.GetGlobalRect().Position+new Vector2(-4,-4);
        }
    }

    // Children inherit the stock roster's position, scale, visibility and lifetime.
    // Leave the native player's hitbox and controller navigation untouched.
    private sealed class Strip
    {
        private readonly NMultiplayerPlayerState row;
        private readonly Control[] stats;
        private readonly HBoxContainer icons;
        private readonly Label vote;
        private readonly record struct Entry(AbstractModel Model,int Amount,bool Shared);
        private readonly List<Entry> shown=[];
        private readonly List<Entry> next=[];

        public Strip(NMultiplayerPlayerState owner)
        {
            row=owner;
            stats=owner.GetNodeOrNull<HBoxContainer>("TopInfoContainer")?.GetChildren().OfType<Control>().ToArray() ?? [];
            icons=Row(row,4);
            icons.Name="CrewPowers";
            icons.MouseFilter=Control.MouseFilterEnum.Ignore;
            vote=Text(row,"",Amber,19);
            vote.AddThemeFontOverride("font",regular);
            vote.AddThemeConstantOverride("outline_size",5);
            vote.AddThemeColorOverride("font_outline_color",TextOutline);
        }

        public void Update(bool combat,MegaCrit.Sts2.Core.Map.MapPoint? point)
        {
            // The selection hitbox can lag behind a name or resource change.
            // Reserve the actual top row even on the game's scaled party list.
            var local=row.GetGlobalTransform().AffineInverse();
            var right=row.Hitbox.GetGlobalRect().End.X;
            foreach (var item in stats)
                if (GodotObject.IsInstanceValid(item) && item.Visible)
                    right=Math.Max(right,item.GetGlobalRect().End.X);
            float x=(local*new Vector2(right,row.GlobalPosition.Y)).X+12;
            vote.Visible=point!=null;
            if (point!=null)
            {
                vote.Text=RoomBots.Place(point);
                vote.Position=new(x,(row.Size.Y-vote.Size.Y)/2);
            }
            icons.Position=new(x,Math.Max(0,(row.Size.Y-38)/2));
            icons.Visible=combat;
            next.Clear();
            if (combat)
            {
                foreach (var p in row.Player.Creature.Powers)
                    if (p.IsVisible && CombatBots.SharedPower(p)) next.Add(new(p,p.DisplayAmount,true));
                if (CombatBots.CurrentTurn(row.Player)?.Upcoming is {} card) next.Add(new(card,0,false));
                foreach (var p in row.Player.Creature.Powers)
                    if (p.IsVisible && !CombatBots.SharedPower(p)) next.Add(new(p,p.DisplayAmount,false));
            }
            if (shown.SequenceEqual(next)) return;
            foreach (var child in icons.GetChildren()) { icons.RemoveChild(child); child.QueueFree(); }
            shown.Clear();
            shown.AddRange(next);
            int count=shown.Count>6 ? 5 : shown.Count;
            for (int i=0;i<count;i++) Draw(shown[i]);
            if (count<shown.Count)
                Icon(null,$"+{shown.Count-count}",Ink,false,false,()=>shown.Skip(count).SelectMany(e=>Tips(e.Model)));
            icons.ResetSize();
        }

        private static IEnumerable<IHoverTip> Tips(AbstractModel model) => model is PowerModel p
            ? p.HoverTips : HoverTipFactory.FromCardWithCardHoverTips((CardModel)model);

        private void Draw(Entry item)
        {
            try
            {
                if (item.Model is PowerModel power)
                    Icon(power.Icon,power.StackType==PowerStackType.Counter ? item.Amount.ToString() : "",
                        power.AmountLabelColor,item.Shared,false,()=>Tips(power));
                else if (item.Model is CardModel card)
                    Icon(card.Portrait,"拟",Amber,false,true,()=>Tips(card));
            }
            catch (Exception ex) { SpireCrewMod.Warn("队伍状态 "+item.Model.Id.Entry,ex); }
        }

        private void Icon(Texture2D? texture,string caption,Color ink,bool shared,bool planned,Func<IEnumerable<IHoverTip>> tips)
        {
            var box=Add(icons,new Control {CustomMinimumSize=new(38,38),MouseFilter=Control.MouseFilterEnum.Stop});
            var border=Wash(shared ? "65421dec" : "0a1621bd",0,0,7);
            border.SetBorderWidthAll(shared ? 2 : 1);
            border.BorderColor=shared ? Amber : planned ? new Color("ffd593b0") : new Color("f5edd648");
            box.Draw+=()=>box.DrawStyleBox(border,new Rect2(Vector2.Zero,box.Size));
            if (texture!=null)
                Add(box,new TextureRect { ExpandMode=TextureRect.ExpandModeEnum.IgnoreSize,
                    StretchMode=TextureRect.StretchModeEnum.KeepAspectCentered,Texture=texture,Position=new(2,2),Size=new(34,34),
                    Modulate=new Color(1,1,1,planned ? .50f : 1),MouseFilter=Control.MouseFilterEnum.Ignore });
            if (caption!="")
            {
                var number=Text(box,caption,ink,caption.Length>3 ? 14 : 18);
                number.AddThemeFontOverride("font",titleFont);
                number.AddThemeConstantOverride("outline_size",5);
                number.AddThemeColorOverride("font_outline_color",Colors.Black);
                number.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
                number.HorizontalAlignment=texture==null ? HorizontalAlignment.Center : HorizontalAlignment.Right;
                number.VerticalAlignment=texture==null ? VerticalAlignment.Center : VerticalAlignment.Bottom;
            }
            box.MouseEntered+=()=>{
                try { NHoverTipSet.CreateAndShow(box,tips(),HoverTip.GetHoverTipAlignment(box)); }
                catch (Exception ex) { SpireCrewMod.Warn("队伍状态说明",ex); }
            };
            box.MouseExited+=()=>NHoverTipSet.Remove(box);
        }
    }
}
