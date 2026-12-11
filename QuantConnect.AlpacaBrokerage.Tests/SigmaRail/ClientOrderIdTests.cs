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
using System.Linq;
using NUnit.Framework;
using QuantConnect.Orders;
using Newtonsoft.Json.Linq;
using QuantConnect.Configuration;
using QuantConnect.Tests.Brokerages;
using System.Collections.Generic;
using StringAssert = NUnit.Framework.Legacy.StringAssert;
using CollectionAssert = NUnit.Framework.Legacy.CollectionAssert;

namespace QuantConnect.Brokerages.Alpaca.Tests.SigmaRail
{
    /// <summary>
    /// Every order goes to Alpaca with its Lean tag in its client_order_id (#900 requirement 1), made unique
    /// for each request because Alpaca refuses a client_order_id it has seen before.
    /// </summary>
    [TestFixture, Category("SigmaRailOffline")]
    public class ClientOrderIdTests
    {
        private static readonly Symbol Aapl = Symbol.Create("AAPL", SecurityType.Equity, Market.USA);
        private StubAlpaca _alpaca;
        private AlpacaBrokerage _brokerage;
        private List<OrderEvent> _events;

        [SetUp]
        public void SetUp()
        {
            _alpaca = new StubAlpaca();
            Config.Reset();
            Config.Set(AlpacaApiAddress.ConfigKey, _alpaca.Address);
            Globals.Reset();
            _brokerage = new AlpacaBrokerage("PKSTUBKEY", "stub-secret", null, true, new OrderProvider(), new SecurityProvider());
            _events = new List<OrderEvent>();
            _brokerage.OrdersStatusChanged += (_, events) => _events.AddRange(events);
            _brokerage.Connect();
        }

        [TearDown]
        public void TearDown()
        {
            _brokerage.Disconnect();
            _brokerage.Dispose();
            _alpaca.Dispose();
            Config.Reset();
            Globals.Reset();
        }

        private List<JObject> Posted(string method)
        {
            return _alpaca.Requests.Where(request => request.Method == method && request.Path.StartsWith("/v2/orders"))
                .Select(request => JObject.Parse(request.Body)).ToList();
        }

        private StopMarketOrder PlaceStop(string tag)
        {
            var order = new StopMarketOrder(Aapl, 10, 195m, DateTime.UtcNow, tag);
            Assert.IsTrue(_brokerage.PlaceOrder(order));
            Assert.AreEqual(OrderStatus.Submitted, _events.Last().Status, "the stub accepted the order");
            return order;
        }

        [Test]
        public void ATaggedOrderCarriesItsTagInItsClientOrderId()
        {
            PlaceStop("v3:attach_stop:ord-1");

            var clientOrderId = (string)Posted("POST").Single()["client_order_id"];
            StringAssert.StartsWith("v3:attach_stop:ord-1|", clientOrderId);
            Assert.LessOrEqual(clientOrderId.Length, 128);
        }

        [Test]
        public void TwoOrdersWithOneTagGetDifferentClientOrderIds()
        {
            PlaceStop("v3:rule-1");
            PlaceStop("v3:rule-1");

            var ids = Posted("POST").Select(body => (string)body["client_order_id"]).ToList();
            Assert.AreEqual(2, ids.Count);
            Assert.AreNotEqual(ids[0], ids[1]);
            Assert.IsTrue(ids.All(id => id.StartsWith("v3:rule-1|")));
        }

        [Test]
        public void AReplaceKeepsTheTagUnderANewClientOrderId()
        {
            var order = PlaceStop("v3:attach_stop:ord-2");
            Assert.IsTrue(_brokerage.UpdateOrder(order));

            var original = (string)Posted("POST").Single()["client_order_id"];
            var replacement = (string)Posted("PATCH").Single()["client_order_id"];
            StringAssert.StartsWith("v3:attach_stop:ord-2|", replacement);
            Assert.AreNotEqual(original, replacement);
        }

        [Test]
        public void AnUntaggedOrderGetsAClientOrderIdWithAnEmptyTag()
        {
            // every order Lean sends is known by its client_order_id, so the reconnect's reconcile recognises it
            PlaceStop("");

            var clientOrderId = (string)Posted("POST").Single()["client_order_id"];
            StringAssert.IsMatch(@"^\|[0-9a-f]{12}$", clientOrderId);
            Assert.AreEqual(string.Empty, AlpacaClientOrderId.TagOf(clientOrderId));
        }

        [Test]
        public void ATagThatFillsAlpacasLimitIsCarriedWhole()
        {
            var tag = "v3:" + new string('x', 112);
            PlaceStop(tag);

            var clientOrderId = (string)Posted("POST").Single()["client_order_id"];
            Assert.AreEqual(128, clientOrderId.Length);
            Assert.AreEqual(tag, AlpacaClientOrderId.TagOf(clientOrderId));
        }

        [Test]
        public void ATooLongTagFailsTheOrderAndSendsNothing()
        {
            var order = new StopMarketOrder(Aapl, 10, 195m, DateTime.UtcNow, "v3:" + new string('x', 113));
            Assert.IsTrue(_brokerage.PlaceOrder(order));

            Assert.AreEqual(OrderStatus.Invalid, _events.Last().Status);
            StringAssert.Contains("115", _events.Last().Message);
            CollectionAssert.IsEmpty(Posted("POST"));
        }

        [Test]
        public void ATooLongTagOnAReplaceFailsTheReplaceAndSendsNothing()
        {
            var order = PlaceStop("v3:attach_stop:ord-4");
            var messages = new List<BrokerageMessageEvent>();
            _brokerage.Message += (_, message) => messages.Add(message);
            order.ApplyUpdateOrderRequest(new UpdateOrderRequest(DateTime.UtcNow, order.Id, new UpdateOrderFields { Tag = "v3:" + new string('x', 113) }));

            Assert.IsFalse(_brokerage.UpdateOrder(order));

            CollectionAssert.IsEmpty(Posted("PATCH"));
            StringAssert.Contains("115", messages.Single(message => message.Type == BrokerageMessageType.Warning).Message);
        }
    }
}
