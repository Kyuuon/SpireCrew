namespace SpireCrew;

[Flags]
internal enum Follow { None=0, Route=1, Event=2, Relic=4 }
internal enum MapView { Nearby, Routes, Full }

internal record SeatSettings(string Model, string Effort, string Tier, string Style = "",
    string Name = "", Follow Follow = Follow.None, bool HearTeam = true,
    bool ViewHands = false, int StartDelayMs = 3000, int PlayDelayMs = 600,
    MapView Map = MapView.Routes, bool Highlights = false, bool Respond = false)
{
    public SeatSettings Preset(int i) => this with {
        Map=(MapView)i, ViewHands=i==2, Highlights=i==2, Respond=i==2
    };
    internal int Profile => Preset((int)Map)==this ? (int)Map : 3;
}
internal record ModelSpec(string Id, string Label, string[] Efforts, string[] Tiers,
    Dictionary<string,string> TierLabels, string DefaultEffort);
internal record Usage(long Total, long Input, long Output, long Cached, long Reasoning);
