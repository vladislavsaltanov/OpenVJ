using System.Diagnostics;
using OpenVJ.Platform.Contract;
using Windows.Win32.Media.Audio;

namespace OpenVJ.Platform.Win.Audio;

/// <summary>
/// Enumerates active Windows render/capture audio endpoints via Core Audio and running Windows processes for
/// per-application loopback capture. All failures degrade to empty lists so the UI stays responsive.
/// </summary>
public sealed class WindowsAudioCaptureCatalog : IAudioCaptureCatalog
{
    /// <summary>[Query] Enumerates active Windows endpoints (<c>eRender</c> when <paramref name="capture"/> is false; <c>eCapture</c> when true).</summary>
    public IReadOnlyList<AudioEndpointInfo> EnumerateEndpoints(bool capture)
    {
        IMMDeviceEnumerator? enumerator = null;
        IMMDeviceCollection? collection = null;
        IMMDevice? defaultDevice = null;

        try
        {
            enumerator = CoreAudioCom.CreateDeviceEnumerator();
            EDataFlow flow = capture ? EDataFlow.eCapture : EDataFlow.eRender;

            string? defaultId = null;
            try
            {
                enumerator.GetDefaultAudioEndpoint(flow, ERole.eMultimedia, out defaultDevice);
                if (defaultDevice is not null)
                    defaultId = CoreAudioCom.ReadDeviceId(defaultDevice);
            }
            catch
            {
                // Headless machines or machines with no microphone have no default endpoint.
            }

            enumerator.EnumAudioEndpoints(flow, DEVICE_STATE.DEVICE_STATE_ACTIVE, out collection);
            if (collection is null)
                return [];

            collection.GetCount(out uint count);
            List<AudioEndpointInfo> endpoints = new((int)count);
            for (uint i = 0; i < count; i++)
            {
                IMMDevice? item = null;
                try
                {
                    collection.Item(i, out item);
                    if (item is null)
                        continue;

                    string? id = CoreAudioCom.ReadDeviceId(item);
                    if (string.IsNullOrWhiteSpace(id))
                        continue;

                    string fallback = $"Audio device {i + 1}";
                    string name = CoreAudioCom.ReadFriendlyName(item, fallback);
                    bool isDefault = defaultId is not null
                        && string.Equals(id, defaultId, StringComparison.OrdinalIgnoreCase);
                    endpoints.Add(new AudioEndpointInfo(id, name, capture, isDefault));
                }
                finally
                {
                    CoreAudioCom.ReleaseCom(item);
                }
            }

            endpoints.Sort(static (a, b) =>
            {
                int def = b.IsDefault.CompareTo(a.IsDefault);
                return def != 0 ? def : StringComparer.CurrentCultureIgnoreCase.Compare(a.Name, b.Name);
            });
            return endpoints;
        }
        catch (Exception failure)
        {
            Trace.WriteLine($"[audio] endpoint enumeration failed: {failure.GetType().Name}: {failure.Message}");
            return [];
        }
        finally
        {
            CoreAudioCom.ReleaseCom(defaultDevice);
            CoreAudioCom.ReleaseCom(collection);
            CoreAudioCom.ReleaseCom(enumerator);
        }
    }

    /// <summary>[Query] Enumerates active Windows processes normalized to executable name (e.g. <c>chrome.exe</c>).</summary>
    public IReadOnlyList<AudioProcessInfo> EnumerateProcesses()
    {
        int selfPid = Environment.ProcessId;
        Dictionary<string, AudioProcessInfo> byExe = new(StringComparer.OrdinalIgnoreCase);

        Process[] processes;
        try
        {
            processes = Process.GetProcesses();
        }
        catch (Exception failure)
        {
            Trace.WriteLine($"[audio] process enumeration failed: {failure.GetType().Name}: {failure.Message}");
            return [];
        }

        foreach (Process process in processes)
        {
            try
            {
                if (process.Id == selfPid || process.Id <= 4)
                    continue;

                string rawName = process.ProcessName;
                if (string.IsNullOrWhiteSpace(rawName)
                    || rawName.Equals("Idle", StringComparison.OrdinalIgnoreCase)
                    || rawName.Equals("System", StringComparison.OrdinalIgnoreCase)
                    || rawName.Equals("audiodg", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string exe = NormalizeExecutableName(rawName);
                string title = ReadSafeWindowTitle(process);
                if (!byExe.TryGetValue(exe, out AudioProcessInfo? existing)
                    || (string.IsNullOrWhiteSpace(existing.DisplayTitle) && !string.IsNullOrWhiteSpace(title)))
                {
                    string display = string.IsNullOrWhiteSpace(title) ? exe : $"{exe} — {title}";
                    byExe[exe] = new AudioProcessInfo(exe, display, process.Id);
                }
            }
            catch
            {
                // Protected or exiting processes reject metadata reads; skip silently.
            }
            finally
            {
                process.Dispose();
            }
        }

        List<AudioProcessInfo> result = new(byExe.Values);
        result.Sort(static (a, b) =>
        {
            bool aWindow = a.DisplayTitle.Length > a.ProcessName.Length;
            bool bWindow = b.DisplayTitle.Length > b.ProcessName.Length;
            int winCmp = bWindow.CompareTo(aWindow);
            return winCmp != 0 ? winCmp : StringComparer.OrdinalIgnoreCase.Compare(a.ProcessName, b.ProcessName);
        });
        return result;
    }

    internal static string NormalizeExecutableName(string rawName)
    {
        string trimmed = rawName.Trim();
        return trimmed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            ? trimmed
            : trimmed + ".exe";
    }

    private static string ReadSafeWindowTitle(Process process)
    {
        try
        {
            return process.MainWindowTitle?.Trim() ?? string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }
}
