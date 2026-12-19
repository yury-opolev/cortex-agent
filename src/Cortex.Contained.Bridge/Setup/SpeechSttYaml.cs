using System.Globalization;
using Cortex.Contained.Contracts.Config;

namespace Cortex.Contained.Bridge.Setup;

/// <summary>Renders the persisted <c>speech.stt</c> options that follow the engine/model lines.</summary>
internal static class SpeechSttYaml
{
    public static string LanguageAndFinalPass(SttConfig stt)
    {
        ArgumentNullException.ThrowIfNull(stt);
        var text = string.Create(CultureInfo.InvariantCulture, $"    language: {stt.Language}{Environment.NewLine}");
        return stt.FinalPass == "detailed"
            ? text
            : text + string.Create(CultureInfo.InvariantCulture, $"    finalPass: {stt.FinalPass}{Environment.NewLine}");
    }
}