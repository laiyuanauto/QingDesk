using System.Text.Json.Serialization;

namespace GestureFlow.App.Ring;

public sealed class RingConfig
{
    public bool PopupAtCursor { get; set; }
    public bool PinRing { get; set; }
    public List<RingSlotConfig> Slots { get; set; } = CreateDefaultSlots();

    internal RingConfig Copy() => new()
    {
        PopupAtCursor = PopupAtCursor,
        PinRing = PinRing,
        Slots = Slots.Select(slot => slot.Copy()).ToList()
    };

    public static List<RingSlotConfig> CreateDefaultSlots()
    {
        var list = new List<RingSlotConfig>(8);
        for (var i = 0; i < 8; i++) list.Add(new RingSlotConfig { Index = i });
        return list;
    }
}

public sealed class RingSlotConfig
{
    public int Index { get; set; }
    public string Name { get; set; } = string.Empty;
    public string OriginalPath { get; set; } = string.Empty;
    public string LaunchTarget { get; set; } = string.Empty;
    public string WorkingDirectory { get; set; } = string.Empty;
    public string IconFileName { get; set; } = string.Empty;
    public bool IsUrl { get; set; }

    internal RingSlotConfig Copy() => (RingSlotConfig)MemberwiseClone();

    [JsonIgnore] public bool IsEmpty => string.IsNullOrWhiteSpace(LaunchTarget);
    [JsonIgnore] public string DisplayTitle => IsEmpty ? "空槽位（可拖入图标）" : Name;
    [JsonIgnore] public string DisplaySubtitle => IsEmpty ? $"槽位 #{Index + 1} · 未绑定目标" : $"槽位 #{Index + 1} · {(IsUrl ? LaunchTarget : OriginalPath)}";

    public void Clear()
    {
        Name = string.Empty;
        OriginalPath = string.Empty;
        LaunchTarget = string.Empty;
        WorkingDirectory = string.Empty;
        IconFileName = string.Empty;
        IsUrl = false;
    }
}
