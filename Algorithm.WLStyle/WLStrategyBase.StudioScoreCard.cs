/*
 * QUANTCONNECT.COM - Democratizing Finance, Empowering Individuals.
 * Lean Algorithmic Trading Engine v2.0. Copyright 2014 QuantConnect Corporation.
 *
 * Licensed under the Apache License, Version 2.0 (the "License");
 * you may not use this file except in compliance with the License.
 * You may obtain a copy of the License at http://www.apache.org/licenses/LICENSE-2.0
 *
 * Unless required by applicable law or agreed to in writing, software
 * distributed under the License is distributed on an "AS IS" BASIS,
 * WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
 * See the License for the specific language governing permissions and
 * limitations under the License.
 */

using System;

namespace QuantConnect.Algorithm.WLStyle
{
    /// <summary>
    /// The Studio scorecard switch: one run parameter that turns the opt-in WL ScoreCard on with
    /// default options after the strategy's <c>Initialize</c> has finished, so a normal Studio run
    /// shows results even when the strategy never calls <see cref="EnableWLScoreCard"/> itself.
    /// Follows the <c>wl-charts</c> switch pattern (WLStrategyBase.StudioCharts.cs): the value is
    /// validated once from the shared <c>PostInitialize</c> seam, after Studio's own overrides have
    /// been applied, so the starting equity the ScoreCard records is the cash after the overrides.
    /// Without the parameter nothing changes; any value other than 'true' or 'false' is refused the
    /// same way an invalid <c>wl-charts</c> value is.
    /// </summary>
    public abstract partial class WLStrategyBase
    {
        /// <summary>Set to <c>true</c> to turn the WL ScoreCard on with default options.</summary>
        public const string StudioScoreCardKey = "wl-scorecard";

        /// <summary>
        /// Sentinel returned by <see cref="GetParameter(string,string)"/> when the switch key is
        /// absent. Distinguishes absent (off) from present-null without reading process-global config.
        /// </summary>
        private const string ScoreCardSwitchAbsent = "\u0001__wl_scorecard_absent__";

        /// <summary>
        /// Validates the switch once the engine has applied job dates and Studio's overrides,
        /// before the first data slice. Invoked from the shared <c>PostInitialize</c> seam in
        /// <c>WLStrategyBase.cs</c>, after <c>ApplyStudioOverrides</c>.
        /// </summary>
        protected void InitializeWLStudioScoreCard()
        {
            // Read only the algorithm's own parameter map. The sentinel default distinguishes
            // an absent key (off) from a present null without touching Config.
            var enabled = GetParameter(StudioScoreCardKey, ScoreCardSwitchAbsent);
            if (ReferenceEquals(enabled, ScoreCardSwitchAbsent) || enabled == ScoreCardSwitchAbsent)
            {
                return;
            }
            if (enabled == null)
            {
                throw new ArgumentException(
                    $"Parameter '{StudioScoreCardKey}' is present but has no value.");
            }

            if (LiveMode)
            {
                throw new InvalidOperationException(
                    $"Studio parameter '{StudioScoreCardKey}' is backtest-only.");
            }
            if (enabled.Length > 32
                || !bool.TryParse(enabled.Trim(), out var isEnabled))
            {
                throw new ArgumentException(
                    $"Parameter '{StudioScoreCardKey}' must be 'true' or 'false', not '{TruncateForError(enabled)}'.",
                    StudioScoreCardKey);
            }
            if (!isEnabled)
            {
                return;
            }

            // Only when the strategy has not enabled the ScoreCard itself in Initialize: its own
            // options and its own starting equity win, and enabling twice would throw.
            if (_wlScoreCardOptions != null)
            {
                return;
            }
            // Called after ApplyStudioOverrides, so the recorded starting equity is the cash after
            // Studio's own overrides were applied.
            EnableWLScoreCard(new WLScoreCardOptions());
        }
    }
}
