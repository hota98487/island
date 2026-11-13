namespace Island.Core.Activities;

/// <summary>То, что пилюля показывает вместо «тишины»: трек, загрузка, таймер и т.д.</summary>
public sealed class ActivityModel
{
    public required string Id { get; init; }

    public required ActivityKind Kind { get; init; }

    public required string Title { get; init; }

    public string? Subtitle { get; init; }

    /// <summary>0..1, если у события есть прогресс.</summary>
    public double? Progress { get; init; }

    public int Priority { get; init; }

    public bool IsActive { get; init; } = true;
}
