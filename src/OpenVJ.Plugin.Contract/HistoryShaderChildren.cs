namespace OpenVJ.Plugin.Contract;

/// <summary>Stable SkSL child names for committed history frames, shared by effects and render backends.</summary>
public static class HistoryShaderChildren
{
    public const int MaxFrames = 16;
    public const string Newest = "histTex";

    private static readonly string[] Names = CreateNames();

    public static string Name(int framesAgo)
    {
        if ((uint)(framesAgo - 1) >= MaxFrames)
            throw new ArgumentOutOfRangeException(nameof(framesAgo), framesAgo, "History frame must be 1..16.");
        return Names[framesAgo - 1];
    }

    private static string[] CreateNames()
    {
        string[] names = new string[MaxFrames];
        names[0] = Newest;
        for (int i = 1; i < names.Length; i++)
            names[i] = $"histTex{i + 1}";
        return names;
    }
}
