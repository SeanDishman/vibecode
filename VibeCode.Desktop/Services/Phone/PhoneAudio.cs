using System.IO;
using NAudio.Wave;

namespace VibeCode.Services;

/// <summary>
/// Audio the phone app records, as the speech engines want it. The phone sends AAC in an MPEG-4 container (about
/// 180 KB a minute, so a few minutes fit under the phone channel's 1 MB request limit); Windows' own Media Foundation
/// decodes it, and it comes out as 16 kHz mono 16-bit WAV, which Groq, Whisper and Windows speech all take. WAV is
/// accepted as well.
/// </summary>
internal static class PhoneAudio
{
    public static readonly WaveFormat SpeechFormat = new(16000, 16, 1);

    /// <summary>The recording as 16 kHz mono WAV, or null when it holds no audio at all.</summary>
    public static byte[]? ToSpeechWav(byte[] audio)
    {
        var path = Path.Combine(Path.GetTempPath(), "vibecode-phone-audio-" + Guid.NewGuid().ToString("N") + (IsWav(audio) ? ".wav" : ".m4a"));
        File.WriteAllBytes(path, audio);
        try
        {
            using var reader = new MediaFoundationReader(path);
            using var resampler = new MediaFoundationResampler(reader, SpeechFormat) { ResamplerQuality = 60 };
            using var output = new MemoryStream();
            WaveFileWriter.WriteWavFileToStream(output, resampler);
            var wav = output.ToArray();
            return wav.Length <= 44 ? null : wav;
        }
        finally
        {
            try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private static bool IsWav(byte[] b) =>
        b.Length > 12 && b[0] == 'R' && b[1] == 'I' && b[2] == 'F' && b[3] == 'F' && b[8] == 'W' && b[9] == 'A' && b[10] == 'V' && b[11] == 'E';
}
