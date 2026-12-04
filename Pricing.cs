// SPDX-License-Identifier: AGPL-3.0-or-later
using System;
namespace RevitGAD;
internal static class Pricing
{
        // USD per 1M tokens: input, output, cache read, cache write (list prices; estimate only).
        // Matched by prefix after stripping an OpenRouter-style "vendor/" prefix; longer ids first.
        private static readonly (string prefix, double[] p)[] Prices =
        {
            ("claude-opus-5", new[] { 5, 25, 0.5, 6.25 }),
            ("claude-fable-5", new[] { 10, 50, 1, 12.5 }),
            ("claude-opus-4-8", new[] { 5, 25, 0.5, 6.25 }),
            ("claude-opus-4-7", new[] { 5, 25, 0.5, 6.25 }),
            ("claude-opus-4-6", new[] { 5, 25, 0.5, 6.25 }),
            ("claude-sonnet-5", new[] { 3, 15, 0.3, 3.75 }),
            ("claude-sonnet-4-6", new[] { 3, 15, 0.3, 3.75 }),
            ("claude-haiku-4-5", new[] { 1, 5, 0.1, 1.25 }),
            ("gpt-5-mini", new[] { 0.25, 2, 0.025, 0 }),
            ("gpt-5-nano", new[] { 0.05, 0.4, 0.005, 0 }),
            ("gpt-5", new[] { 1.25, 10, 0.125, 0 }),
            ("gpt-4.1-mini", new[] { 0.4, 1.6, 0.1, 0 }),
            ("gpt-4.1", new[] { 2, 8, 0.5, 0 }),
            ("o4-mini", new[] { 1.1, 4.4, 0.275, 0 }),
            ("o3", new[] { 2, 8, 0.5, 0 }),
        };

        /// <summary>List-price estimate, or null when the model's price is unknown (OpenRouter reports the real cost instead).</summary>
        public static double? EstimateCost(string model, long input, long output, long cacheRead, long cacheWrite)
        {
            string id = (model ?? "").Trim().ToLowerInvariant();
            int slash = id.IndexOf('/');
            if (slash >= 0) id = id.Substring(slash + 1);
            id = id.Replace("claude-opus-4.", "claude-opus-4-").Replace("claude-sonnet-4.", "claude-sonnet-4-").Replace("claude-haiku-4.", "claude-haiku-4-");
            foreach (var (prefix, p) in Prices)
                if (id.StartsWith(prefix, StringComparison.Ordinal))
                    return (input * p[0] + output * p[1] + cacheRead * p[2] + cacheWrite * p[3]) / 1e6;
            return null;
        }

}
