using System.Collections.Immutable;

namespace OpenVJ.Plugin.Contract;

/// <summary>One color keyframe inside a <see cref="GradientValue"/> at normalized position [0..1].</summary>
public readonly record struct GradientStop(float Position, float R, float G, float B, float A = 1f)
{
    /// <summary>[Query] Clamps position and RGBA channels to finite [0..1] bounds.</summary>
    public GradientStop Clamped() => new(
        Clamp01(Position, 0f),
        Clamp01(R, 0f),
        Clamp01(G, 0f),
        Clamp01(B, 0f),
        Clamp01(A, 1f));

    private static float Clamp01(float v, float fallback)
        => float.IsFinite(v) ? Math.Clamp(v, 0f, 1f) : fallback;
}

/// <summary>
/// Immutable multi-stop color gradient (2..8 stops) shared by effects, presets, and UI without Skia coupling.
/// </summary>
public sealed class GradientValue : IEquatable<GradientValue>
{
    public const int MinStops = 2;
    public const int MaxStops = 8;

    private readonly ImmutableArray<GradientStop> _stops;

    private GradientValue(ImmutableArray<GradientStop> stops, bool stepInterpolation)
    {
        _stops = stops;
        StepInterpolation = stepInterpolation;
    }

    public IReadOnlyList<GradientStop> Stops => _stops;

    public bool StepInterpolation { get; }

    /// <summary>
    /// [Command] Builds a normalized gradient sorted by stop position (clamped to 2..8 stops).
    /// </summary>
    public static GradientValue Create(IEnumerable<GradientStop> stops, bool stepInterpolation = false)
    {
        ArgumentNullException.ThrowIfNull(stops);

        List<GradientStop> list = new(MaxStops);
        foreach (GradientStop stop in stops)
        {
            if (list.Count >= MaxStops)
                break;
            list.Add(stop.Clamped());
        }

        if (list.Count == 0)
        {
            list.Add(new GradientStop(0f, 0f, 0f, 0f, 1f));
            list.Add(new GradientStop(1f, 1f, 1f, 1f, 1f));
        }
        else if (list.Count == 1)
        {
            GradientStop only = list[0];
            list[0] = only with { Position = 0f };
            list.Add(only with { Position = 1f });
        }

        // Insertion sort by position preserves caller order on equal positions and avoids delegate allocs.
        for (int i = 1; i < list.Count; i++)
        {
            GradientStop current = list[i];
            int j = i - 1;
            while (j >= 0 && list[j].Position > current.Position)
            {
                list[j + 1] = list[j];
                j--;
            }
            list[j + 1] = current;
        }

        return new GradientValue(ImmutableArray.CreateRange(list), stepInterpolation);
    }

    /// <summary>[Query] Samples the gradient at normalized <paramref name="t"/> matching the SkSL shader curve.</summary>
    public (float R, float G, float B, float A) Evaluate(float t)
    {
        float x = float.IsFinite(t) ? Math.Clamp(t, 0f, 1f) : 0f;
        GradientStop first = _stops[0];
        float r = first.R, g = first.G, b = first.B, a = first.A;

        for (int i = 1; i < _stops.Length; i++)
        {
            float p0 = _stops[i - 1].Position;
            GradientStop s1 = _stops[i];
            float p1 = s1.Position;
            float w = p1 > p0 + 0.0001f
                ? Math.Clamp((x - p0) / (p1 - p0), 0f, 1f)
                : (x >= p1 ? 1f : 0f);
            float factor = StepInterpolation ? (x >= p1 ? 1f : 0f) : w;
            r += (s1.R - r) * factor;
            g += (s1.G - g) * factor;
            b += (s1.B - b) * factor;
            a += (s1.A - a) * factor;
        }

        return (r, g, b, a);
    }

    /// <summary>
    /// [Command] Packs stops into fixed 8-entry uniform spans (<paramref name="colorsRgba"/> len &gt;= 32,
    /// <paramref name="positions"/> len &gt;= 8) without heap allocation.
    /// </summary>
    public void WriteUniformData(Span<float> colorsRgba, Span<float> positions, out float count, out float stepFlag)
    {
        if (colorsRgba.Length < MaxStops * 4)
            throw new ArgumentException($"Expected at least {MaxStops * 4} floats.", nameof(colorsRgba));
        if (positions.Length < MaxStops)
            throw new ArgumentException($"Expected at least {MaxStops} floats.", nameof(positions));

        colorsRgba[..(MaxStops * 4)].Clear();
        positions[..MaxStops].Clear();
        int n = Math.Min(_stops.Length, MaxStops);
        for (int i = 0; i < n; i++)
        {
            GradientStop s = _stops[i];
            int c = i * 4;
            colorsRgba[c] = s.R;
            colorsRgba[c + 1] = s.G;
            colorsRgba[c + 2] = s.B;
            colorsRgba[c + 3] = s.A;
            positions[i] = s.Position;
        }

        count = n;
        stepFlag = StepInterpolation ? 1f : 0f;
    }

    public bool Equals(GradientValue? other)
    {
        if (ReferenceEquals(this, other))
            return true;
        if (other is null || StepInterpolation != other.StepInterpolation || _stops.Length != other._stops.Length)
            return false;

        for (int i = 0; i < _stops.Length; i++)
        {
            if (_stops[i] != other._stops[i])
                return false;
        }

        return true;
    }

    public override bool Equals(object? obj) => Equals(obj as GradientValue);

    public override int GetHashCode()
    {
        HashCode hash = new();
        hash.Add(StepInterpolation);
        for (int i = 0; i < _stops.Length; i++)
            hash.Add(_stops[i]);
        return hash.ToHashCode();
    }
}

/// <summary>Starter 1-click gradient palettes shipped with the gradient editor and catalog effects.</summary>
public static class GradientPresets
{
    public static GradientValue Thermal { get; } = GradientValue.Create([
        new(0.00f, 0.05f, 0.03f, 0.16f),
        new(0.35f, 0.72f, 0.10f, 0.35f),
        new(0.70f, 0.98f, 0.55f, 0.08f),
        new(1.00f, 1.00f, 0.98f, 0.72f),
    ]);

    public static GradientValue CyberNeon { get; } = GradientValue.Create([
        new(0.00f, 0.04f, 0.06f, 0.18f),
        new(0.45f, 0.18f, 0.90f, 0.92f),
        new(0.80f, 0.96f, 0.18f, 0.72f),
        new(1.00f, 1.00f, 0.96f, 1.00f),
    ]);

    public static GradientValue Acid { get; } = GradientValue.Create([
        new(0.00f, 0.05f, 0.08f, 0.05f),
        new(0.40f, 0.25f, 0.95f, 0.18f),
        new(0.78f, 0.95f, 0.96f, 0.15f),
        new(1.00f, 1.00f, 1.00f, 0.92f),
    ]);

    public static GradientValue Sunset { get; } = GradientValue.Create([
        new(0.00f, 0.12f, 0.05f, 0.26f),
        new(0.42f, 0.85f, 0.24f, 0.42f),
        new(0.75f, 0.99f, 0.58f, 0.20f),
        new(1.00f, 1.00f, 0.92f, 0.58f),
    ]);

    public static GradientValue Plasma { get; } = GradientValue.Create([
        new(0.00f, 0.06f, 0.03f, 0.53f),
        new(0.33f, 0.62f, 0.11f, 0.62f),
        new(0.67f, 0.93f, 0.47f, 0.32f),
        new(1.00f, 0.94f, 0.98f, 0.13f),
    ]);

    public static GradientValue Duotone { get; } = GradientValue.Create([
        new(0.00f, 0.06f, 0.12f, 0.24f),
        new(1.00f, 0.96f, 0.86f, 0.68f),
    ]);

    public static GradientValue Rainbow { get; } = GradientValue.Create([
        new(0.00f, 0.95f, 0.15f, 0.20f),
        new(0.25f, 0.95f, 0.85f, 0.15f),
        new(0.50f, 0.15f, 0.92f, 0.45f),
        new(0.75f, 0.20f, 0.45f, 0.98f),
        new(1.00f, 0.90f, 0.18f, 0.92f),
    ]);

    public static IReadOnlyList<(string Id, string Title, GradientValue Value)> All { get; } =
    [
        ("thermal", "Thermal", Thermal),
        ("cyber_neon", "Cyber Neon", CyberNeon),
        ("acid", "Acid", Acid),
        ("sunset", "Sunset", Sunset),
        ("plasma", "Plasma", Plasma),
        ("duotone", "Duotone", Duotone),
        ("rainbow", "Rainbow", Rainbow),
    ];
}
