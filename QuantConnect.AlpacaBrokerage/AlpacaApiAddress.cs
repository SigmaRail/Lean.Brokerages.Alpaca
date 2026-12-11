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
using Alpaca.Markets;
using QuantConnect.Configuration;

namespace QuantConnect.Brokerages.Alpaca
{
    /// <summary>
    /// The Alpaca addresses the brokerage uses. With the <see cref="ConfigKey"/> config value unset or empty they are
    /// Alpaca's own paper and live addresses, unchanged. When it is set, every address keeps its path but goes to that
    /// host and port instead: the REST APIs with its scheme, the streams with the matching web socket scheme.
    /// Tests point it at a stand-in for Alpaca, so it takes only a host on this machine (a loopback address or localhost)
    /// or a container beside it (a name with no dot, as on a Docker network); any other host is refused, so the
    /// keys can't be sent off the machine to something that isn't Alpaca.
    /// </summary>
    public static class AlpacaApiAddress
    {
        /// <summary>
        /// The config key of the address that replaces Alpaca's hosts, for example <c>http://127.0.0.1:5123</c>
        /// </summary>
        public const string ConfigKey = "alpaca-api-url";

        /// <summary>
        /// The paper environment, at the configured address if one is set
        /// </summary>
        public static IEnvironment Paper => Apply(Environments.Paper, Config.Get(ConfigKey));

        /// <summary>
        /// The live environment, at the configured address if one is set
        /// </summary>
        public static IEnvironment Live => Apply(Environments.Live, Config.Get(ConfigKey));

        /// <summary>
        /// Returns the environment with every address moved to the given host, or the environment itself when the address is empty
        /// </summary>
        public static IEnvironment Apply(IEnvironment environment, string address)
        {
            if (string.IsNullOrWhiteSpace(address))
            {
                return environment;
            }

            var root = new Uri(address, UriKind.Absolute);
            if (root.Scheme != Uri.UriSchemeHttp && root.Scheme != Uri.UriSchemeHttps)
            {
                throw new ArgumentException($"{ConfigKey} must be an http or https address, got '{address}'");
            }
            if (!IsLocal(root))
            {
                throw new ArgumentException($"{ConfigKey} takes only a host on this machine or a container beside it, got '{address}'");
            }
            var socketScheme = root.Scheme == Uri.UriSchemeHttps ? "wss" : "ws";

            Uri Move(Uri uri, string scheme) => new UriBuilder(uri) { Scheme = scheme, Host = root.Host, Port = root.Port }.Uri;

            return new Address(
                Move(environment.AlpacaTradingApi, root.Scheme),
                Move(environment.AlpacaDataApi, root.Scheme),
                Move(environment.AlpacaStreamingApi, socketScheme),
                Move(environment.AlpacaDataStreamingApi, socketScheme),
                Move(environment.AlpacaCryptoStreamingApi, socketScheme),
                Move(environment.AlpacaNewsStreamingApi, socketScheme),
                Move(environment.AlpacaOptionsStreamingApi, socketScheme));
        }

        private static bool IsLocal(Uri root)
        {
            if (root.HostNameType is UriHostNameType.IPv4 or UriHostNameType.IPv6)
            {
                return System.Net.IPAddress.IsLoopback(System.Net.IPAddress.Parse(root.DnsSafeHost));
            }
            return root.IsLoopback || !root.Host.Contains('.');
        }

        private sealed record Address(
            Uri AlpacaTradingApi,
            Uri AlpacaDataApi,
            Uri AlpacaStreamingApi,
            Uri AlpacaDataStreamingApi,
            Uri AlpacaCryptoStreamingApi,
            Uri AlpacaNewsStreamingApi,
            Uri AlpacaOptionsStreamingApi) : IEnvironment;
    }
}
