namespace SpireCrew;

internal static partial class Crew
{
    // Only humans can address or control seats. Agent speech can satisfy an explicit wait.
    internal static void Hear(ulong sender,string text,bool commandsOnly=false)
    {
        if (text.Length==0 || QuickReload.Loading ||
            LocalPlayers.Service is not {} service) return;
        bool local=sender==service.NetId;
        // Never interpret a command or a mention from another Agent.
        if (LocalPlayers.IsSeat(sender))
        {
            if (LocalPlayers.HasLocal)
                for (int i=1;i<=LocalPlayers.Count;i++)
                    if (LocalPlayers.Owns(i) && LocalPlayers.Id(i)!=sender && Config(i).HearTeam)
                        Get(i).Team.Add($"{Name(LocalPlayers.Slot(sender))} · {text}");
            return;
        }
        int target=0;
        if (text[0] is '@' or '＠')
        {
            var end=text.IndexOfAny([' ', '，', ',', '：', ':']);
            if (end<2) return;
            if (!int.TryParse(text.AsSpan(1,end-1),out target))
            {
                for (int i=1;i<=LocalPlayers.Count;i++)
                {
                    var alias=Name(i);
                    if (string.IsNullOrEmpty(alias) || text.Length<=alias.Length+1 ||
                        !text.AsSpan(1,alias.Length).Equals(alias,StringComparison.OrdinalIgnoreCase) ||
                        text[alias.Length+1] is not (' ' or '，' or ',' or '：' or ':')) continue;
                    if (target!=0) { if (local) CrewPanel.Toast("名字重复，请用 @编号"); return; }
                    target=i;
                    end=1+alias.Length;
                }
            }
            if (target<1 || target>LocalPlayers.Count) return;
            text=text[(end+1)..].Trim();
            if (text.Length==0) return;
        }
        bool command=text is "/wait" or "/go";
        if (command)
        {
            // The sender issues an authenticated control request. Receiving chat
            // clients must not also apply the command when the room echoes it.
            if (!local) return;
            if (target>0 && !SeatControl.CanControl(target)) { CrewPanel.Toast("需要创建者授予操作权限"); return; }
            for (int i=1;i<=LocalPlayers.Count;i++)
                if (target==i || target==0 && LocalPlayers.Owns(i))
                {
                    if (run==null) Pause(i,text=="/wait");
                    else SeatControl.Pause(i,text=="/wait");
                }
            return;
        }
        if (commandsOnly || !LocalPlayers.HasLocal) return;
        var speaker=local ? null : TeamChat.Name(sender);
        for (int i=1;i<=LocalPlayers.Count;i++)
        {
            if (!LocalPlayers.Owns(i) || target!=0 && i!=target || !local && !Config(i).HearTeam) continue;
            var seat=Get(i);
            if (Manual.Slot==i || SeatControl.Driver(i)!=0) continue;
            seat.AgentWakeFor=null;
            bool authorized=local || SeatControl.CanControl(i,sender);
            if (!local && (target==0 || !authorized && (run==null || seat.Paused) &&
                (seat.Chat!=null || Environment.TickCount64<seat.NextMention)))
            {
                seat.Team.Add($"{speaker} · {text}");
                seat.Waiting=null; // a shared human message can wake a submitted input without spending an Agent reply
                continue;
            }
            if (!local) seat.NextMention=Environment.TickCount64+2000;
            if (run!=null && !seat.Paused)
            {
                // Advice can prompt the player to act. It never grants control.
                seat.Sender=authorized && (seat.Direct.Count==0 || seat.Sender==sender) ? sender : 0;
                seat.Direct.Add($"{speaker ?? "创建者"} · {text}");
                seat.Wake();
                seat.StopDecision();
            }
            else _=Chat(i,seat,text,sender,speaker);
        }
    }

    public static void Pause(int slot,bool pause)
    {
        if (!LocalPlayers.Owns(slot) || Manual.Slot==slot) return;
        var a=Get(slot);
        a.Chat?.Cancel();
        a.Paused=pause;
        var input=a.Review;
        a.ReleaseInput();
        a.Review=input;
        a.AgentWakeFor=null;
        if (pause) a.StopDecision();
        if (!pause) a.Ready();
    }

    // Lobby, paused seats and phases without an open game input.
    private static async Task Chat(int slot,PlayerSeat a,string text,ulong sender,string? speaker)
    {
        a.Chat?.Cancel();
        using var cts=new CancellationTokenSource();
        a.Chat=cts;
        try
        {
            var player=run?.GetPlayer(a.Id);
            var turn=CombatBots.CurrentTurn(player);
            bool control=speaker==null || SeatControl.CanControl(slot,sender);
            string state=player==null ? LocalPlayers.Character(slot) : CombatBots.Describe(player);
            var reply=await Exchange(slot,a,"chat",$"No live game action in this request. canPause={control} paused={a.Paused} turn={turn?.Reply() ?? "none"} {state}",text,cts.Token,speaker);
            if (reply==null || cts.IsCancellationRequested) return;
            if (reply.Pause is bool pause && control && (speaker==null || SeatControl.CanControl(slot,sender)))
            {
                a.Chat=null;
                if (run==null) Pause(slot,pause);
                else SeatControl.Pause(slot,pause);
            }
            Speak(a,reply.Say);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) {}
        catch (Exception ex) { SpireCrewMod.Warn("对话",ex); }
        finally { if (a.Chat==cts) a.Chat=null; }
    }
}
