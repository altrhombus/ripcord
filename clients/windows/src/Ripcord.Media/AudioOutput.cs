using Ripcord.Media.Interop;

namespace Ripcord.Media;

/// <summary>
/// Managed façade over the native WASAPI <see cref="AudioRenderer"/>. Call <see cref="Start"/> first, then
/// read <see cref="SampleRate"/>/<see cref="Channels"/> and push interleaved float PCM at that format.
/// </summary>
public sealed class AudioOutput : IDisposable
{
    private readonly AudioRenderer _renderer = new();
    private bool _started;

    public int SampleRate => (int)_renderer.SampleRate;
    public int Channels => (int)_renderer.Channels;

    public void Start()
    {
        if (_started)
        {
            return;
        }

        _renderer.Initialize();
        _renderer.Start();
        _started = true;
    }

    /// <summary>Submit a full buffer of interleaved float PCM at <see cref="SampleRate"/>/<see cref="Channels"/>.</summary>
    public void SubmitFloatPcm(float[] interleaved) => SubmitFloatPcm(interleaved, interleaved.Length);

    /// <summary>
    /// Submit the first <paramref name="sampleCount"/> entries of a reused buffer, without allocating.
    /// </summary>
    public void SubmitFloatPcm(float[] interleaved, int sampleCount)
    {
        if (_started && sampleCount > 0)
        {
            _renderer.SubmitFloatPcm(interleaved, (uint)sampleCount);
        }
    }

    public void Dispose()
    {
        if (_started)
        {
            _renderer.Stop();
            _started = false;
        }
    }
}
