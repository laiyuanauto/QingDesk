using System.Windows.Media;

namespace QingDesk.Models;

public enum DesktopItemCategory
{
    App,
    Folder,
    File
}

public sealed class DesktopItem
{
    public required string FullPath { get; init; }
    public required string DisplayName { get; init; }
    public required DesktopItemCategory Category { get; init; }
    public bool IsPublicDesktop { get; init; }
    public DateTime LastWriteTime { get; init; }
    public ImageSource? Icon { get; set; }
}

public sealed class DockAppItem
{
    public required string FullPath { get; init; }
    public required string DisplayName { get; init; }
    public ImageSource? Icon { get; init; }
    internal bool HasCustomIcon { get; init; }
    public bool CanMoveLeft { get; init; }
    public bool CanMoveRight { get; init; }
    public string FallbackInitial => string.IsNullOrWhiteSpace(DisplayName) ? "?" : DisplayName.Trim()[..1].ToUpperInvariant();
}

public sealed class ConversationItem
{
    public required string Id { get; init; }
    public required string Title { get; init; }
    public required string WorkspaceName { get; init; }
    public string? WorkspacePath { get; init; }
    public DateTimeOffset UpdatedAt { get; init; }
    public bool IsRunning { get; init; }
    internal bool IsIdle { get; init; }
    public string RelativeTime { get; init; } = "";
}

public sealed class RecentFolderItem
{
    public required string FullPath { get; init; }
    public required string Name { get; init; }
    public required string ParentHint { get; init; }
    public DateTime LastAccessed { get; init; }
}

public sealed class WeatherData
{
    public required string City { get; init; }
    public double? Latitude { get; init; }
    public double? Longitude { get; init; }
    public double TemperatureC { get; init; }
    public double ApparentTempC { get; init; }
    public double HighTempC { get; init; }
    public double LowTempC { get; init; }
    public int WeatherCode { get; init; }
    public bool IsDay { get; init; } = true;
    public string ConditionText { get; init; } = "";
    public string Glyph { get; init; } = "☀";
    public DateTime UpdatedAt { get; init; } = DateTime.Now;
}

public sealed class CityCandidate
{
    public required string Name { get; init; }
    public string Admin { get; init; } = "";
    public string Country { get; init; } = "";
    public double Latitude { get; init; }
    public double Longitude { get; init; }
    public string DisplayLabel => string.IsNullOrWhiteSpace(Admin)
        ? $"{Name} ({Country})"
        : $"{Name} · {Admin}";
}
