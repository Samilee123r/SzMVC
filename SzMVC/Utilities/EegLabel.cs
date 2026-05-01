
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
        /// Returns the label at <paramref name="channelIndex"/> when the list
        /// is non-null and long enough, otherwise returns "CH{channelIndex}".
        ///
        /// Accepts both <c>IReadOnlyList&lt;string&gt;</c> and <c>string[]</c>
        /// because <c>string[]</c> implements the interface, so a single
        /// overload covers every call site.
        /// </summary>
        internal static string Resolve(IReadOnlyList<string>? labels, int channelIndex)
        => labels != null && channelIndex >= 0 && channelIndex < labels.Count
        ? labels[channelIndex]
        : $"CH{channelIndex}";
    }
}

