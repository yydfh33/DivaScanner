using System.Media;
using System.Reflection;

namespace DivaScanner.WinForms;

/// <summary>
/// Plays a short sound when one of the three long pieces of work finishes, so the window need not
/// be watched. A scan takes about six minutes on a large mod folder, and a batch repair or a restore
/// of several mods is in the same range.
///
/// The three sounds are embedded in the executable rather than kept beside it, so moving the
/// executable cannot leave them behind. Nothing here goes through the Windows notification
/// channel, which Windows settings can block.
/// </summary>
public static class Chime
{
    /// <summary>Three ascending notes, when a scan has finished.</summary>
    public static void ScanFinished() => Play("scan-done.wav");

    /// <summary>Two notes, low then high, when a repair has written at least one file.</summary>
    public static void RepairFinished() => Play("repair-done.wav");

    /// <summary>One note with a faint overtone, when files have been put back.</summary>
    public static void RestoreFinished() => Play("restore-done.wav");

    // Play() hands the sound to the sound device and returns at once, so the SoundPlayer must stay
    // reachable until it has finished -- otherwise it can be collected mid-sound. Holding the last
    // one is enough: the three events never overlap.
    private static SoundPlayer? _sounding;

    private static void Play(string name)
    {
        try
        {
            var asm = Assembly.GetExecutingAssembly();
            // Matched by its ending rather than by the full resource name: MSBuild derives that
            // name from the root namespace and the folder, and a rename of either would silence
            // the sound without any build error.
            var resource = Array.Find(asm.GetManifestResourceNames(),
                                      n => n.EndsWith(name, StringComparison.OrdinalIgnoreCase));
            if (resource == null)
            {
                Log.Info("SOUND", $"{name} 不在可执行文件里，本次不发声");
                return;
            }

            using var wav = asm.GetManifestResourceStream(resource)!;
            var player = new SoundPlayer(wav);
            // Load reads the whole sound into memory while the stream is still open; Play on its
            // own would read it on another thread, after the using block has closed the stream.
            player.Load();
            _sounding?.Dispose();
            _sounding = player;
            player.Play();
        }
        catch (Exception ex)
        {
            // No sound device, or the device is held by something else. The work itself has
            // finished either way, so the failure is written down and nothing is shown.
            Log.Info("SOUND", $"{name} 未能播放：{ex.Message}");
        }
    }
}
