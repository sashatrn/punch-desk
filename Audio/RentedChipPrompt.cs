using System.Diagnostics;
using SoundFlow.Backends.MiniAudio;
using SoundFlow.Components;
using SoundFlow.Providers;
using SoundFlow.Structs;

namespace PunchDesk.Audio;

internal static class RentedChipPrompt
{
    private static readonly SemaphoreSlim Playback = new(1, 1);

    public static Task<bool> PlayAsync(int volume) => Task.Run(async () =>
    {
        await Playback.WaitAsync().ConfigureAwait(false);
        try
        {
            // Generated offline with Piper's Ukrainian voice (Tetiana, CC0 training data).
            // https://huggingface.co/rhasspy/piper-voices/blob/main/uk/uk_UA/ukrainian_tts/medium/MODEL_CARD
            using var clip = typeof(RentedChipPrompt).Assembly.GetManifestResourceStream("PunchDesk.Audio.return-rented-card.wav")
                ?? throw new InvalidOperationException("The rented-chip audio resource is missing.");
            using var engine = new MiniAudioEngine();
            var format = AudioFormat.DvdHq;
            using var device = engine.InitializePlaybackDevice(null, format);
            using var provider = new StreamDataProvider(engine, format, clip);
            using var player = new SoundPlayer(engine, format, provider) { Volume = volume / 100f };
            var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            player.PlaybackEnded += (_, _) => ended.TrySetResult();
            device.MasterMixer.AddComponent(player);
            try
            {
                device.Start();
                player.Play();
                await ended.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                return true;
            }
            finally
            {
                device.Stop();
                device.MasterMixer.RemoveComponent(player);
            }
        }
        catch (Exception error) when (error is InvalidOperationException or IOException or TimeoutException
            or NotSupportedException or DllNotFoundException or EntryPointNotFoundException)
        {
            Trace.TraceWarning("Could not play the rented-chip prompt: {0}", error.Message);
            return false;
        }
        finally
        {
            Playback.Release();
        }
    });
}
