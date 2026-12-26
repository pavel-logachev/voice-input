namespace VoiceInput.Asr.Worker;

/// <summary>A loaded speech model: 16 kHz mono float samples in, text out.</summary>
internal interface IRecognizer : IDisposable
{
    string Backend { get; }

    string Transcribe(float[] samples);
}
