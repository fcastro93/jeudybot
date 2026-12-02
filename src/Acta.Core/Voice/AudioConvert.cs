using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace Acta.Core.Voice;

public static class AudioConvert
{
    /// <summary>Convierte un WAV cualquiera a mono de 16 kHz y 16 bits, el formato que espera Whisper.</summary>
    public static void ToWhisperWav(string inputWav, string outputWav)
    {
        using var reader = new WaveFileReader(inputWav);
        ISampleProvider samples = reader.ToSampleProvider();
        if (samples.WaveFormat.Channels == 2) samples = new StereoToMonoSampleProvider(samples);
        if (samples.WaveFormat.SampleRate != 16000) samples = new WdlResamplingSampleProvider(samples, 16000);
        WaveFileWriter.CreateWaveFile16(outputWav, samples);
    }
}
