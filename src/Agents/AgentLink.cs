using System.IO.Pipes;
using System.Text;
using System.Text.Json;

namespace SpireCrew;

internal sealed record Observation(string Session,int Seat,string Kind,string Options,object? State,
    string[] Results,string? Message,SeatSettings Settings,string? Speaker=null,string[]? Team=null,bool Progress=true);

internal sealed record Reply(long Id,JsonElement Action,string? Say,bool? Pause,
    Usage? Usage,string? Model,string? Error,ModelSpec[]? Models,string? Phase=null,int? Route=null);

// One provider per game instance. The other end starts independently.
// Godot dispatches these continuations on the main thread, including cancellation.
internal static class AgentLink
{
#if CREW_SMOKE
    private const string PipeName="SpireCrew.Test.v1";
#else
    private const string PipeName="SpireCrew.Player.v1";
#endif
    private static readonly JsonSerializerOptions Json=new(JsonSerializerDefaults.Web);
    private static readonly CancellationTokenSource Lifetime=new();
    private static readonly Dictionary<long,(TaskCompletionSource<Reply> Result,Action<string>? Progress)> Requests=[];
    private static readonly SemaphoreSlim Writes=new(1);
    private static NamedPipeServerStream? pipe;
    private static long sequence;
    private static bool started;
    public static bool Connecting { get; private set; }

    public static void Stop()
    {
        Lifetime.Cancel();
        pipe?.Dispose();
    }

    public static async void End(string session)
    {
        if (pipe is not { IsConnected:true } server) return;
        try { await Write(server,new {op="end",session},Lifetime.Token); }
        catch (Exception) { /* The peer also releases seats when the pipe closes. */ }
    }

    public static async void Refresh()
    {
#if CREW_SMOKE
        if (Smoke.Fixture)
        {
            Crew.Catalog([new("mock","mock",["low"],["default"],new(),"low")],"");
            return;
        }
#endif
        if (!started)
        {
            started=true;
            Crew.Catalog([],"请启动本机 Agent 玩家");
            _=Listen();
            return;
        }
        if (Connecting) return;
        if (pipe?.IsConnected!=true) { Crew.Catalog([],"请启动本机 Agent 玩家"); return; }
        Connecting=true;
        try
        {
            using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var reply=await Request("models",null,timeout.Token);
            var models=reply.Models?.Where(m=>m is { Id.Length:>0, Label.Length:>0, Efforts:not null,
                Tiers.Length:>0, TierLabels:not null }).ToArray() ?? [];
            Crew.Catalog(models,reply.Error ?? (models.Length==0 ? "外部玩家未提供模型" : ""));
        }
        catch { Crew.Catalog([],"获取模型失败，将自动重试"); }
        finally { Connecting=false; }
    }

    private static async Task Listen()
    {
        var ct=Lifetime.Token;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var server=new NamedPipeServerStream(PipeName,PipeDirection.InOut,1,
                    PipeTransmissionMode.Byte,PipeOptions.Asynchronous|PipeOptions.CurrentUserOnly);
                pipe=server;
                await server.WaitForConnectionAsync(ct);
                using var input=new StreamReader(server,Encoding.UTF8,false,4096,true);
                Refresh();
                while (await input.ReadLineAsync(ct) is {} line)
                {
                    if (line.Length>1_048_576) break;
                    var reply=JsonSerializer.Deserialize<Reply>(line,Json);
                    if (reply==null || !Requests.TryGetValue(reply.Id,out var pending)) continue;
                    if (reply.Phase is {} phase) pending.Progress?.Invoke(phase);
                    else pending.Result.TrySetResult(reply);
                }
            }
            catch (Exception) { if (ct.IsCancellationRequested) return; }
            finally
            {
                pipe=null;
                foreach (var pending in Requests.Values.ToArray()) pending.Result.TrySetException(new IOException());
                if (!ct.IsCancellationRequested) Crew.Catalog([],"本机 Agent 未连接");
            }
            if (!ct.IsCancellationRequested) await Task.Delay(500);
        }
    }

    private static async Task Write(NamedPipeServerStream server,object data,CancellationToken token)
    {
        var bytes=Encoding.UTF8.GetBytes(JsonSerializer.Serialize(data,Json)+"\n");
        await Writes.WaitAsync(token);
        try { await server.WriteAsync(bytes,token); }
        finally { Writes.Release(); }
    }

    private static async Task<Reply> Request(string op,Observation? observation,CancellationToken token,Action<string>? progress=null)
    {
        var server=pipe ?? throw new IOException();
        long id=++sequence;
        var waiter=new TaskCompletionSource<Reply>(TaskCreationOptions.RunContinuationsAsynchronously);
        Requests.Add(id,(waiter,progress));
        try
        {
            await Write(server,new {id,op,observation},token);
            return await waiter.Task.WaitAsync(token);
        }
        finally
        {
            Requests.Remove(id);
            if (token.IsCancellationRequested && server.IsConnected)
                _=Cancel(server,id);
        }
    }

    // A non-reading peer must not extend the decision deadline through cancellation.
    private static async Task Cancel(NamedPipeServerStream server,long id)
    {
        using var limit=new CancellationTokenSource(TimeSpan.FromSeconds(1));
        try { await Write(server,new {id,op="cancel"},limit.Token); }
        catch { if (server==pipe) server.Dispose(); }
    }

    public static async Task<Reply?> Play(Observation observation,PlayerSeat seat,CancellationToken ct)
    {
        using var timer=CancellationTokenSource.CreateLinkedTokenSource(ct,Lifetime.Token);
        bool chat=observation.Kind=="chat";
        int seconds=18 << Math.Min(2,chat ? 0 : seat.Failures);
        timer.CancelAfter(TimeSpan.FromSeconds(seconds));
        int stage=0;
        void Progress(string phase)
        {
            // A phase may advance the deadline once. Repeated progress cannot
            // keep a wedged request alive. Old players use the original timer.
            if (timer.IsCancellationRequested) return;
            var (next,limit,status)=phase switch {
                "queued" => (1,120,"排队中"),
                "thinking" => (2,seconds,"思考中"),
                "retry" => (3,72,"服务端重试中"),
                _ => (0,0,"")
            };
            if (next<=stage) return;
            stage=next;
            timer.CancelAfter(TimeSpan.FromSeconds(limit));
            if (!chat) seat.Status=status;
        }
        try
        {
            Reply? reply;
#if CREW_SMOKE
            if (Smoke.Fixture)
            {
                var text=await Smoke.FixtureReply(observation).WaitAsync(timer.Token);
                if (string.IsNullOrEmpty(text)) return null;
                reply=JsonSerializer.Deserialize<Reply>(text,Json)! with { Usage=new(15,12,3,0,0),Model="mock" };
            }
            else
#endif
            reply=await Request("play",observation,timer.Token,Progress);
            if (ct.IsCancellationRequested) return null;
            if (reply?.Usage is { Total:>=0 } u)
            {
                seat.Tokens+=u.Total; seat.Input+=u.Input; seat.Output+=u.Output;
                seat.Cached+=u.Cached; seat.Reasoning+=u.Reasoning;
            }
            else seat.Unknown++;
            if (reply==null || reply.Error is { Length:>0 })
            {
                if (observation.Kind!="chat") seat.Error=SpireCrewMod.Clip(reply?.Error ?? "外部玩家未返回决定",80);
                return null;
            }
            return reply;
        }
        catch (Exception e)
        {
            if (!ct.IsCancellationRequested)
            {
                if (!chat) seat.Error=e is not OperationCanceledException ? "本机 Agent 连接中断" :
                    stage==1 ? "本机排队超时" : stage==3 ? "服务端重试超时" : "外部玩家响应超时";
                seat.Unknown++;
#if CREW_SMOKE
                Godot.GD.PrintErr("[CrewTest] "+e.Message);
#endif
            }
            return null;
        }
    }
}
