using System;

namespace TxtAIEditor.Controls
{
    internal static class PresetTextBox
    {
        internal static string NormalizePresetContent(string? value)
        {
            return (value ?? string.Empty)
                .Replace("\r\n", "\n", StringComparison.Ordinal)
                .Replace("\r", "\n", StringComparison.Ordinal);
        }

        internal static string NormalizeTextBoxLineEndings(string? value)
        {
            return NormalizePresetContent(value).Replace("\n", "\r\n", StringComparison.Ordinal);
        }
    }
}
