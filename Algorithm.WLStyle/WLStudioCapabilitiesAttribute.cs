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
    /// Declares the Studio opt-in capabilities a strategy honours (for example
    /// <c>wl-symbols</c>, <c>wl-sizer</c>, <c>wl-sizer-amount</c>). Studio's catalog reads this
    /// from assembly metadata with <see cref="System.Reflection.Metadata"/>; the strategy is never
    /// loaded or executed. The declaration is purely additive and does not change runtime behavior:
    /// Lean remains authoritative and still rejects a supplied key the strategy does not honour.
    /// </summary>
    [AttributeUsage(AttributeTargets.Class, AllowMultiple = false, Inherited = true)]
    public sealed class WLStudioCapabilitiesAttribute : Attribute
    {
        /// <summary>The adapter contract version this declaration was authored against.</summary>
        public int Version { get; }

        /// <summary>The exact <c>wl-*</c> keys the strategy consumes through the Studio helpers.</summary>
        public string[] Keys { get; }

        public WLStudioCapabilitiesAttribute(int version, params string[] keys)
        {
            Version = version;
            Keys = keys ?? Array.Empty<string>();
        }
    }
}