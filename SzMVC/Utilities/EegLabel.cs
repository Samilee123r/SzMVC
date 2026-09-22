
/// <summary>
/// Authors: V1:Kyle Thomson, V2:Samantha Roberts
/// Date: April 2026
/// Organization: Anticonvulsant Drug Development (ADD) Program, University of Utah
///
/// File Contents
/// Shared utility for resolving a human-readable channel label from an
/// index. Centralises the fallback logic ("CH{n}") so it is not repeated
/// in SeizureCaptureService, MainWindowViewModel, and EEGPlot.
/// </summary>

using System.Collections.Generic;

namespace SzMVC
{
    internal static class EegLabel
    {
        /// <summary>
        /// Returns a trimmed, file-name-safe label at <paramref name="channelIndex"/>.
        /// Missing or empty labels fall back to "CH{channelIndex}".
        ///
        /// Accepts both <c>IReadOnlyList&lt;string&gt;</c> and <c>string[]</c>
        /// because <c>string[]</c> implements the interface, so a single
        /// overload covers every call site.
        /// </summary>
        internal static string Resolve(IReadOnlyList<string>? labels, int channelIndex)
        {
            string? label = labels != null && channelIndex >= 0 && channelIndex < labels.Count
                ? labels[channelIndex]
                : null;

            return Sanitize(label, channelIndex);
        }

        /// <summary>
        /// Canonicalises an ACQ channel label for use in summary fields and
        /// generated file names. Commas remain disallowed for compatibility with
        /// legacy comma-delimited summaries and previously generated file names.
        /// </summary>
        internal static string Sanitize(string? label, int channelIndex)
        {
            string value = (label ?? string.Empty).Trim();
            if (value.Length == 0)
                return $"CH{channelIndex}";

            char[] characters = value.ToCharArray();

            for (int index = 0; index < characters.Length; index++)
            {
                char character = characters[index];
                if (char.IsControl(character) ||
                    character == ',' ||
                    "\\/:*?\"<>|".IndexOf(character) >= 0)
                {
                    characters[index] = '_';
                }
            }

            // Windows also rejects file names ending in a space or period.
            string sanitized = new string(characters).Trim().TrimEnd('.');
            return sanitized.Length > 0
                ? sanitized
                : $"CH{channelIndex}";
        }
    }
}

