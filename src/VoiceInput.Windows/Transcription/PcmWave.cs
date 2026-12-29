using System.Text;
using VoiceInput.Core.Audio;

namespace VoiceInput.Windows.Transcription;

/// <summary>Encodes a recording as a mono PCM16 WAV file in memory, the format every cloud engine receives.</summary>
internal static class PcmWave
{
    private const int HeaderSize = 44;

    /// <summary>Size of the WAV file for this recording, known before anything is encoded.</summary>
    public static long SizeOf(RecordedAudio audio) => HeaderSize + ((long)audio.Samples.Length * sizeof(short));

    public static byte[] Encode(RecordedAudio audio)
    {
        var dataSize = checked(audio.Samples.Length * sizeof(short));
        using var memory = new MemoryStream(HeaderSize + dataSize);
        using (var writer = new BinaryWriter(memory, Encoding.UTF8, leaveOpen: true))
        {
            writer.Write("RIFF"u8);
            writer.Write(36 + dataSize);
            writer.Write("WAVE"u8);
            writer.Write("fmt "u8);
            writer.Write(16);
            writer.Write((short)1);
            writer.Write((short)1);
            writer.Write(audio.SampleRate);
            writer.Write(audio.SampleRate * sizeof(short));
            writer.Write((short)sizeof(short));
            writer.Write((short)16);
            writer.Write("data"u8);
            writer.Write(dataSize);
            foreach (var sample in audio.Samples)
            {
                var scaled = (int)MathF.Round(Math.Clamp(sample, -1f, 1f) * 32767f);
                writer.Write((short)Math.Clamp(scaled, short.MinValue, short.MaxValue));
            }
        }

        return memory.ToArray();
    }
}
