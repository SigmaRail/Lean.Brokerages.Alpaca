/*
 * SigmaRail addition to QuantConnect's Lean.Brokerages.Alpaca.
 * Copyright 2026 SigmaRail.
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
using System.Text.RegularExpressions;

namespace QuantConnect.Brokerages.Alpaca
{
    /// <summary>
    /// Carries a Lean order's tag in Alpaca's client_order_id, so the tag can be read back from Alpaca, for example
    /// when open orders are restored after a restart. Alpaca refuses a client_order_id it has seen before, and one tag
    /// can be on many orders and on every replace of an order, so each request gets the tag, a separator and a fresh
    /// nonce: <c>{tag}|{12 hex digits}</c>, the tag empty for an untagged order, at most 128 characters, Alpaca's limit. A tag longer than <see cref="MaxTagLength"/>
    /// is refused rather than cut: a cut tag would come back as another tag.
    /// </summary>
    public static class AlpacaClientOrderId
    {
        /// <summary>
        /// Alpaca's limit on the length of a client_order_id
        /// </summary>
        public const int MaxLength = 128;

        private const char Separator = '|';
        private const int NonceLength = 12;

        /// <summary>
        /// The longest tag a client_order_id can carry
        /// </summary>
        public const int MaxTagLength = MaxLength - NonceLength - 1;
        private static readonly Regex Pattern = new(@"^(?<tag>.*)\|[0-9a-f]{12}$", RegexOptions.Compiled | RegexOptions.Singleline);

        /// <summary>
        /// A new client_order_id for an order with this tag. An order with no tag gets one too, with an empty tag, so every
        /// order Lean sends is known by its client_order_id.
        /// </summary>
        /// <exception cref="ArgumentException">The tag is longer than <see cref="MaxTagLength"/>.</exception>
        public static string For(string tag)
        {
            tag ??= string.Empty;
            if (tag.Length > MaxTagLength)
            {
                throw new ArgumentException($"The order's tag is {tag.Length} characters; Alpaca's client_order_id carries at most {MaxTagLength}.", nameof(tag));
            }
            return $"{tag}{Separator}{Guid.NewGuid().ToString("N")[..NonceLength]}";
        }

        /// <summary>
        /// The tag a client_order_id made by <see cref="For"/> carries; empty for any other client_order_id
        /// </summary>
        public static string TagOf(string clientOrderId)
        {
            if (string.IsNullOrEmpty(clientOrderId))
            {
                return string.Empty;
            }
            var match = Pattern.Match(clientOrderId);
            return match.Success ? match.Groups["tag"].Value : string.Empty;
        }
    }
}
