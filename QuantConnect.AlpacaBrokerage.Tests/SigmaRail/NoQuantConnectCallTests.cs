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

using System.Linq;
using NUnit.Framework;
using CollectionAssert = NUnit.Framework.Legacy.CollectionAssert;
using StringAssert = NUnit.Framework.Legacy.StringAssert;
using QuantConnect.Util;
using QuantConnect.Orders;
using QuantConnect.Configuration;
using QuantConnect.Tests.Brokerages;

namespace QuantConnect.Brokerages.Alpaca.Tests.SigmaRail
{
    /// <summary>
    /// The brokerage starts with no QuantConnect account, token or call: against a stub of Alpaca, with
    /// QuantConnect's API address pointed at a second stub that must receive nothing, and every host off this
    /// machine, QuantConnect's included, made unreachable by a trap proxy that must see no request (ADR 0100).
    /// </summary>
    [TestFixture, Category("SigmaRailOffline")]
    public class NoQuantConnectCallTests
    {
        private StubAlpaca _alpaca;
        private StubServer _quantConnect;
        private TrapProxy _offMachine;
        private AlpacaBrokerage _brokerage;

        [SetUp]
        public void SetUp()
        {
            _alpaca = new StubAlpaca();
            _quantConnect = new StubServer();
            _offMachine = new TrapProxy();
            Config.Reset();
            Config.Set(AlpacaApiAddress.ConfigKey, _alpaca.Address);
            Config.Set("api-url", _quantConnect.Address);
            Config.Set("job-user-id", "0");
            Config.Set("api-access-token", "");
            Config.Set("job-organization-id", "");
            Globals.Reset();
        }

        [TearDown]
        public void TearDown()
        {
            _brokerage?.Disconnect();
            _brokerage?.Dispose();
            _brokerage = null;
            _alpaca.Dispose();
            _quantConnect.Dispose();
            _offMachine.Dispose();
            Config.Reset();
            Globals.Reset();
        }

        [Test]
        public void StartsAgainstAlpacaWithNoQuantConnectCall()
        {
            _brokerage = new AlpacaBrokerage("PKSTUBKEY", "stub-secret", null, true, new OrderProvider(), new SecurityProvider());
            _brokerage.Connect();

            Assert.IsTrue(_brokerage.IsConnected);
            var cash = _brokerage.GetCashBalance();
            Assert.AreEqual(100000m, cash.Single(amount => amount.Currency == "USD").Amount);
            CollectionAssert.IsEmpty(_brokerage.GetAccountHoldings());
            CollectionAssert.IsEmpty(_brokerage.GetOpenOrders());

            var paths = _alpaca.Requests.Select(request => request.Path).ToList();
            CollectionAssert.Contains(paths, "/v2/account");
            CollectionAssert.Contains(paths, "/v2/orders");
            Assert.IsTrue(_alpaca.Requests.Any(request => request.IsWebSocket && request.Path == "/stream"), "the trade update stream connects to the stub");
            CollectionAssert.IsEmpty(_quantConnect.Requests, "no request reaches QuantConnect's API");
            CollectionAssert.IsEmpty(_offMachine.Hosts, "no request leaves the machine, to QuantConnect or anywhere else");
        }

        [TestCase("https://www.quantconnect.com/api/v2/authenticate")]
        [TestCase("http://api.quantconnect.com/")]
        public void TheTrapHoldsQuantConnectsHostsUnreachable(string address)
        {
            using var client = new System.Net.Http.HttpClient();
            Assert.That(() => client.GetAsync(address).SynchronouslyAwaitTaskResult().EnsureSuccessStatusCode(), Throws.Exception);
            CollectionAssert.Contains(_offMachine.Hosts, new System.Uri(address).Host);
        }

        [Test]
        public void AddressKeyMovesEveryAlpacaAddressToTheStub()
        {
            var paper = AlpacaApiAddress.Paper;
            var stub = new System.Uri(_alpaca.Address);
            foreach (var address in new[] { paper.AlpacaTradingApi, paper.AlpacaDataApi, paper.AlpacaStreamingApi, paper.AlpacaDataStreamingApi,
                paper.AlpacaCryptoStreamingApi, paper.AlpacaNewsStreamingApi, paper.AlpacaOptionsStreamingApi })
            {
                Assert.AreEqual(stub.Host, address.Host);
                Assert.AreEqual(stub.Port, address.Port);
            }
            Assert.AreEqual("ws", paper.AlpacaStreamingApi.Scheme);
            Assert.AreEqual("/stream", paper.AlpacaStreamingApi.AbsolutePath);
            Assert.AreEqual("/v2/iex", paper.AlpacaDataStreamingApi.AbsolutePath);
        }

        [TestCase("http://127.0.0.1:5123")]
        [TestCase("http://localhost:5123")]
        [TestCase("http://[::1]:5123")]
        public void TheAddressKeyTakesAHostOnThisMachine(string address)
        {
            Assert.AreEqual(new System.Uri(address).Host, AlpacaApiAddress.Apply(global::Alpaca.Markets.Environments.Paper, address).AlpacaTradingApi.Host);
        }

        [TestCase("https://paper-api.alpaca.example.com")]
        [TestCase("http://10.0.0.5:5123")]
        [TestCase("http://203.0.113.7")]
        // #916: a name with no dot can be completed by a DNS search domain and resolve off the machine
        [TestCase("http://sigmarail-test-alpaca-probe-42-stub:18761")]
        [TestCase("http://alpaca:18761")]
        public void TheAddressKeyRefusesAHostOffThisMachine(string address)
        {
            var refusal = Assert.Throws<System.ArgumentException>(() => AlpacaApiAddress.Apply(global::Alpaca.Markets.Environments.Paper, address));
            StringAssert.Contains(AlpacaApiAddress.ConfigKey, refusal.Message);
        }

        [TestCase("http://172.18.0.2:18761")]
        [TestCase("http://172.18.255.7")]
        [TestCase("http://[fd00:0:0:12::5]:18761")]
        public void TheAddressKeyTakesAnAddressOnADockerNetworkTheEngineIsOn(string address)
        {
            // #916: the probe's stand-in is a container on the engine's own Docker network, named by its IP address
            WithEngineNetworks(() =>
                Assert.AreEqual(new System.Uri(address).Host, AlpacaApiAddress.Apply(global::Alpaca.Markets.Environments.Paper, address).AlpacaTradingApi.Host));
        }

        [TestCase("http://172.19.0.2:18761")]
        [TestCase("http://10.0.0.5:5123")]
        [TestCase("http://[fd00:0:0:13::5]:18761")]
        [TestCase("http://sigmarail-test-alpaca-probe-42-stub:18761")]
        public void TheAddressKeyRefusesAnAddressOnNoNetworkTheEngineIsOn(string address)
        {
            WithEngineNetworks(() =>
            {
                var refusal = Assert.Throws<System.ArgumentException>(() => AlpacaApiAddress.Apply(global::Alpaca.Markets.Environments.Paper, address));
                StringAssert.Contains(AlpacaApiAddress.ConfigKey, refusal.Message);
            });
        }

        private static void WithEngineNetworks(System.Action test)
        {
            var networks = AlpacaApiAddress.EngineNetworks;
            AlpacaApiAddress.EngineNetworks = () => new[]
            {
                (System.Net.IPAddress.Parse("172.18.0.3"), 16),
                (System.Net.IPAddress.Parse("fd00:0:0:12::3"), 64),
            };
            try
            {
                test();
            }
            finally
            {
                AlpacaApiAddress.EngineNetworks = networks;
            }
        }

        [Test]
        public void NoAddressKeyKeepsAlpacasOwnAddresses()
        {
            Config.Set(AlpacaApiAddress.ConfigKey, "");
            Assert.AreSame(global::Alpaca.Markets.Environments.Paper, AlpacaApiAddress.Paper);
            Assert.AreSame(global::Alpaca.Markets.Environments.Live, AlpacaApiAddress.Live);
        }
    }
}
