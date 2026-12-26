using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;
using MegaCrit.Sts2.Core.Runs;

namespace SpireCrew;

internal static partial class RoomBots
{
    private static bool Voting(IRunState run) =>
        NMapScreen.Instance is { IsOpen:true, IsTravelEnabled:true, IsTraveling:false } ||
        run.Players.Any(p=>!LocalPlayers.IsSeat(p.NetId) && Confirmed(p)!=null);

    internal static MapVote? Confirmed(Player player)
    {
        var sync=Game.MapSelectionSynchronizer;
        var votes=MapVotes(sync);
        int i=player.RunState.GetPlayerSlotIndex(player);
        return (uint)i<votes.Count && votes[i] is {} v && v.mapGenerationCount==sync.MapGenerationCount ? v : null;
    }

    [HarmonyPostfix, HarmonyPatch(typeof(MapSelectionSynchronizer),nameof(MapSelectionSynchronizer.PlayerVotedForMapCoord))]
    private static void ConfirmVote(Player player,MapLocation source,MapVote? destination)
    {
        if (LocalPlayers.Count==0 || destination is not {} vote || player.RunState.MapLocation!=source || Confirmed(player)!=vote) return;
        CrewPanel.SystemLine($"{TeamChat.Name(player.NetId)} · 已投第 {vote.coord.col+1} 列");
        int slot=LocalPlayers.Slot(player.NetId);
        if (slot==0 || !LocalPlayers.Owns(slot)) return;
        var fact=$"地图投票 · 第 {vote.coord.col+1} 列";
        Crew.Record(slot,fact);
        Crew.Status(slot,fact);
    }

    internal static MapPoint[] Branches(IRunState run)
    {
        var map=run.Map;
        if (run.CurrentMapPoint is not {} from) return [map.StartingMapPoint];
        if (from==map.BossMapPoint) return map.SecondBossMapPoint is {} boss ? [boss] : [];
        if (from.coord.row==map.GetRowCount()-1) return [map.BossMapPoint];
        return MapTravel.GetTravelablePointsFrom(run,from).OrderBy(p=>p.coord.col).ToArray();
    }

    internal static Ballot? ChatBallot(Player? player)
    {
        if (player==null || Game.IsChangingRooms || CombatManager.Instance.IsInProgress ||
            !Voting(player.RunState) || Branches(player.RunState) is not {Length:>0} points) return null;
        return new(player,points);
    }

    internal static string Place(MapPoint point) => $"第{point.coord.col+1}列"+(point.PointType switch {
        MapPointType.Shop=>"商店",MapPointType.RestSite=>"营火",MapPointType.Treasure=>"宝箱",
        MapPointType.Monster=>"战斗",MapPointType.Elite=>"精英",MapPointType.Boss=>"首领",
        MapPointType.Ancient=>"先古之民",_=>"未知"
    });

    internal sealed class Ballot(Player player,MapPoint[] points)
    {
        private readonly MapLocation source=player.RunState.MapLocation;
        private readonly int generation=Game.MapSelectionSynchronizer.MapGenerationCount;

        public bool Matches(MapPoint[] live) => source==player.RunState.MapLocation &&
            generation==Game.MapSelectionSynchronizer.MapGenerationCount &&
            points.SequenceEqual(live,ReferenceEqualityComparer.Instance);

        public int Vote(Player voter) => Confirmed(voter) is {} v ? Array.FindIndex(points,p=>p.coord.Equals(v.coord)) : -1;

        public string? Commit(int slot,ulong sender,int choice)
        {
            if (choice < -1 || choice>=points.Length || Game.IsChangingRooms || !Matches(Branches(player.RunState)) ||
                !SeatControl.Drives(slot) || !Voting(player.RunState)) return null;
            if (Crew.Config(slot).Follow.HasFlag(Follow.Route)) return "这次我按真人多数票走。";
            var here=For(player).Visit;
            here.Map=this;
            here.Agreement=(sender,choice);
            var seat=Crew.Get(slot);
            if (seat.Current?.Kind=="map") seat.StopDecision();
            return choice<0 ? $"这次跟{TeamChat.PlayerName(sender)}投。" : $"这次我选{Place(points[choice])}。";
        }

        public string Describe(MapView view)
        {
            var rows=points.Select((p,i)=>{
                var names=player.RunState.Players.Where(v=>Vote(v)==i).Select(v=>TeamChat.PlayerName(v.NetId));
                var next=view==MapView.Nearby ? string.Join(',',p.Children.Select(c=>c.PointType)) : Reachable(p);
                return $"{i} {Place(p)} → {next} 已投[{string.Join(',',names)}]";
            });
            string summary=string.Join('\n',rows);
            if (view!=MapView.Full) return summary;
            var map=player.RunState.Map;
            static string Key(MapPoint p) => $"{p.coord.row}.{p.coord.col+1}";
            var all=map.GetAllMapPoints().Append(map.StartingMapPoint).Append(map.BossMapPoint);
            if (map.SecondBossMapPoint is {} boss) all=all.Append(boss);
            return summary+"\n本幕 层.列 类型>后继\n"+string.Join(' ',all.Distinct().OrderBy(p=>p.coord.row)
                .ThenBy(p=>p.coord.col).Select(p=>$"{Key(p)}{p.PointType}>{string.Join(',',p.Children.Select(Key))}"));
        }

        private static string Reachable(MapPoint start)
        {
            var seen=new HashSet<MapPoint>{start};
            var queue=new Queue<(MapPoint Point,int Steps)>();
            var nearest=new Dictionary<MapPointType,int>();
            queue.Enqueue((start,0));
            while (queue.TryDequeue(out var row))
                foreach (var p in row.Point.Children)
                {
                    if (!seen.Add(p)) continue;
                    if (p.PointType is MapPointType.Shop or MapPointType.RestSite or MapPointType.Elite or MapPointType.Treasure)
                        nearest.TryAdd(p.PointType,row.Steps+1);
                    queue.Enqueue((p,row.Steps+1));
                }
            return "各自最短步数 "+string.Join(',',nearest.Select(x=>$"{x.Key}+{x.Value}"));
        }
    }
}
