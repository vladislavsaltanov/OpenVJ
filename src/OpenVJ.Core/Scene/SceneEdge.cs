namespace OpenVJ.Core.Scene;

/// <summary>
/// Directed connection into <see cref="ToPort"/> of the target node. Ports are zero-based here; the merge
/// contract (spec §7.4) speaks of ports 1..N, so graph port <c>k</c> is contract port <c>k + 1</c>.
/// </summary>
public readonly record struct SceneEdge(string FromInstanceId, string ToInstanceId, int ToPort);
