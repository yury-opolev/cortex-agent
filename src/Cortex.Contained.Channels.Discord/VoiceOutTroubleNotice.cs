using Cortex.Contained.Speech;

namespace Cortex.Contained.Channels.Discord;

/// <summary>
/// Last-resort safety tier: when all synthesis for a sentence fails (empty PCM even after the engine's
/// retry), the pre-baked "trouble speaking" notice plays once per response instead of silence.
/// </summary>
internal sealed class VoiceOutTroubleNotice(VoiceGender gender)
{
    // Also reset by a barge-in on another thread; a benign bool write.
    private bool played;

    /// <summary>A new response follows: it may warn again.</summary>
    public void Reset() => this.played = false;

    /// <summary>The notice's audio for this response, or null when it already played (or there is no clip).</summary>
    public AudioItem? Take(string sentence, int epoch, float gain)
    {
        var notice = VoiceNoticeAudio.TroubleSpeaking(gender);
        if (this.played || notice.Length == 0)
        {
            return null;
        }

        this.played = true;

        // The clip is 48 kHz mono whatever the TTS source rate is: no resampling.
        var pcm = VoiceOutPcm.ToStereo48k(notice, needsResample: false, 48000, gain);
        const int frameBytes = 960 * 2 * 2;
        return new AudioItem(sentence, pcm, (pcm.Length + frameBytes - 1) / frameBytes, epoch);
    }
}
