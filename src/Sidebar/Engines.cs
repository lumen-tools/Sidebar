namespace Sidebar;

/// <summary>
/// One building block (overlay, FPS limit, frame gen, surround, shader). Milestone 1 only has placeholders that log
/// what they would do; the real engines plug in here later without the panel changing.
/// </summary>
public interface IEngine
{
    string Name { get; }
    void Apply(GameInfo? game, PanelSettings settings);
}

internal sealed class PlaceholderEngine(string name, Func<PanelSettings, string> describe) : IEngine
{
    private string? _last;
    public string Name { get; } = name;

    public void Apply(GameInfo? game, PanelSettings settings)
    {
        var now = describe(settings);
        if (now == _last) return;
        _last = now;
        Log.Info($"[{Name}] {(game?.Exe ?? "desktop")}: {now}");
    }
}

/// <summary>Applies the settings of the current game to every engine whenever the game or a setting changes.</summary>
public sealed class EngineHost
{
    private readonly IReadOnlyList<IEngine> _engines =
    [
        new PlaceholderEngine("overlay", s => $"level {s.Overlay}"),
        new PlaceholderEngine("fps-limit", s => $"limit {s.FpsLimit}"),
        new PlaceholderEngine("frame-gen", s => $"mode {s.FrameGen}"),
        new PlaceholderEngine("surround", s => s.Surround ? $"on, {s.SurroundMode}" : "off"),
        new PlaceholderEngine("shader", s => s.Shader ? "on" : "off"),
    ];

    public void Apply(GameInfo? game, PanelSettings settings)
    {
        foreach (var engine in _engines)
        {
            try { engine.Apply(game, settings); }
            catch (Exception ex) { Log.Error($"engine {engine.Name} failed", ex); }
        }
    }
}
