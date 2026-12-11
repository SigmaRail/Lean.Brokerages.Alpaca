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
using OrderStatus = QuantConnect.Orders.OrderStatus;
using QuantConnect.Brokerages.Alpaca.Tests.Models;
using Alpaca.Markets;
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
        private List<BrokerageMessageEvent> _messages;
        private SecurityProvider _securities;

        [SetUp]
        public void SetUp()
        {
            _alpaca = new StubAlpaca();
            Config.Reset();
            Config.Set(AlpacaApiAddress.ConfigKey, _alpaca.Address);
            Globals.Reset();
            _securities = new SecurityProvider();
            _brokerage = new AlpacaBrokerage("PKSTUBKEY", "stub-secret", null, true, new OrderProvider(), _securities);
            _events = new List<OrderEvent>();
            _brokerage.OrdersStatusChanged += (_, events) => _events.AddRange(events);
            _messages = new List<BrokerageMessageEvent>();
            _brokerage.Message += (_, message) => _messages.Add(message);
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
        public void AnOrderWhoseAnswerIsLostIsSubmittedWhenAlpacaHasIt()
        {
            _alpaca.LoseAnswer = request => request is { Method: "POST", Path: "/v2/orders" };
            var order = new StopMarketOrder(Aapl, 10, 195m, DateTime.UtcNow, "v3:attach_stop:ord-7");

            Assert.IsTrue(_brokerage.PlaceOrder(order));

            var id = _alpaca.Orders.Keys.Single().ToString();
            Assert.AreEqual(OrderStatus.Submitted, _events.Last().Status, $"Alpaca holds the order; Lean says {_events.Last().Message}");
            Assert.AreEqual(id, order.BrokerId.Single());
            Assert.IsTrue(_alpaca.Requests.Any(request => request.Path == "/v2/orders:by_client_order_id"), "the order was looked up by its client_order_id");
        }

        [Test]
        public void ACrossZeroOrderWhoseAnswerIsLostIsSubmittedWhenAlpacaHasIt()
        {
            var security = TestsHelpers.GetSecurity(200m, SecurityType.Equity, symbol: "AAPL", market: Market.USA);
            security.Holdings.SetHoldings(200m, 10);
            _securities[Aapl] = security;
            _alpaca.LoseAnswer = request => request is { Method: "POST", Path: "/v2/orders" };
            // a sale of 15 from a holding of 10: the first part closes the 10
            var order = new QuantConnect.Orders.MarketOrder(Aapl, -15, DateTime.UtcNow, "v3:exit|0000000000c1");

            Assert.IsTrue(_brokerage.PlaceOrder(order));

            var posted = _alpaca.Orders.Values.Single();
            Assert.AreEqual("10", (string)posted["qty"]);
            Assert.AreEqual(OrderStatus.Submitted, _events.Last().Status, $"Alpaca holds the order; Lean says {_events.Last().Message}");
            Assert.AreEqual((string)posted["id"], order.BrokerId.Single());
        }

        [Test]
        public void AnOrderThatNeverReachedAlpacaEndsInvalid()
        {
            _alpaca.Fail = request => request is { Method: "POST", Path: "/v2/orders" };
            var order = new StopMarketOrder(Aapl, 10, 195m, DateTime.UtcNow, "v3:attach_stop:ord-8");

            Assert.IsTrue(_brokerage.PlaceOrder(order));

            Assert.AreEqual(OrderStatus.Invalid, _events.Last().Status);
            CollectionAssert.IsEmpty(_alpaca.Orders);
            CollectionAssert.IsEmpty(order.BrokerId);
            Assert.AreEqual(2, Lookups(), "Alpaca was asked, and asked again after a pause, before its not-found stood");
        }

        [TestCase(422, "{\"code\":42210000,\"message\":\"qty must be > 0\"}", "qty must be > 0")]
        [TestCase(403, "{\"code\":40310000,\"message\":\"insufficient buying power\"}", "insufficient buying power")]
        public void AnOrderAlpacaRefusesEndsInvalidAndNeverStopsTheAlgorithm(int status, string body, string reason)
        {
            // #916: Alpaca refused the order, so a lookup that then fails doesn't stop the algorithm: the order ends Invalid,
            // with a warning that Alpaca couldn't be asked. The lookups fail here.
            _alpaca.Refuse = request => request is { Method: "POST", Path: "/v2/orders" } ? (status, body) : null;
            _alpaca.Fail = request => request.Path == "/v2/orders:by_client_order_id";
            var order = new StopMarketOrder(Aapl, 10, 195m, DateTime.UtcNow, "v3:attach_stop:ord-10");

            Assert.IsTrue(_brokerage.PlaceOrder(order));

            Assert.AreEqual(OrderStatus.Invalid, _events.Last().Status);
            StringAssert.Contains(reason, _events.Last().Message);
            Assert.AreEqual(3, Lookups(), "a refused order is still looked up, in case the refusal was of a resend");
            Assert.IsFalse(_messages.Any(message => message.Type == BrokerageMessageType.Error), "the algorithm keeps running");
            var warning = _messages.Single(message => message.Type == BrokerageMessageType.Warning && message.Code == "OrderRefusedUnconfirmed");
            StringAssert.Contains(reason, warning.Message);
        }

        [Test]
        public void AnOrderAlpacaRefusesAndHasNotEndsInvalidWithoutWaiting()
        {
            // #916: after a refusal, one not-found answer stands: no 2 s wait for a slow request under the stream lock.
            _alpaca.Refuse = request => request is { Method: "POST", Path: "/v2/orders" }
                ? (422, "{\"code\":42210000,\"message\":\"qty must be > 0\"}")
                : null;
            var order = new StopMarketOrder(Aapl, 10, 195m, DateTime.UtcNow, "v3:attach_stop:ord-13");

            Assert.IsTrue(_brokerage.PlaceOrder(order));

            Assert.AreEqual(OrderStatus.Invalid, _events.Last().Status);
            Assert.AreEqual(1, Lookups());
        }

        [TestCase("client_order_id must be unique")]
        [TestCase("duplicate order")]
        public void AnOrderRefusedAsARepeatIsLookedUpWhateverTheRefusalSays(string refusal)
        {
            // The client resends a request whose answer it lost (a timed-out socket, a 503), and Alpaca refuses the resend
            // although it took the first. Its words for that refusal aren't verified, so no wording is relied on.
            _alpaca.Refuse = request =>
            {
                if (request is not { Method: "POST", Path: "/v2/orders" })
                {
                    return null;
                }
                var sent = JObject.Parse(request.Body);
                var taken = StubAlpaca.Order(Guid.NewGuid(), (string)sent["client_order_id"], (string)sent["symbol"],
                    (string)sent["qty"], (string)sent["side"], (string)sent["type"], stopPrice: (string)sent["stop_price"]);
                _alpaca.Orders[(Guid)taken["id"]] = taken;
                return (422, "{\"code\":40010001,\"message\":\"" + refusal + "\"}");
            };
            var order = new StopMarketOrder(Aapl, 10, 195m, DateTime.UtcNow, "v3:attach_stop:ord-11");

            Assert.IsTrue(_brokerage.PlaceOrder(order));

            Assert.AreEqual(OrderStatus.Submitted, _events.Last().Status, $"Alpaca holds the order; Lean says {_events.Last().Message}");
            Assert.AreEqual(_alpaca.Orders.Keys.Single().ToString(), order.BrokerId.Single());
            Assert.AreEqual(1, Lookups());
        }

        [TestCase(408)]
        [TestCase(502)]
        public void AnOrderWhoseAnswerSaysNothingDefiniteIsLookedUp(int status)
        {
            // A timeout or a server error doesn't say whether Alpaca took the order: it is looked up, and not-found stands.
            _alpaca.Refuse = request => request is { Method: "POST", Path: "/v2/orders" }
                ? (status, "{\"code\":" + status + "10000,\"message\":\"try again\"}")
                : null;
            var order = new StopMarketOrder(Aapl, 10, 195m, DateTime.UtcNow, "v3:attach_stop:ord-12");

            Assert.IsTrue(_brokerage.PlaceOrder(order));

            Assert.AreEqual(OrderStatus.Invalid, _events.Last().Status);
            Assert.AreEqual(2, Lookups());
        }

        private int Lookups()
        {
            return _alpaca.Requests.Count(request => request.Path == "/v2/orders:by_client_order_id");
        }

        [Test]
        public void AnOrderWhoseSlowRequestLandsAfterTheFirstLookupIsSubmitted()
        {
            // The POST's answer is lost, and Alpaca shows the order only after the first lookup: the slow request landed late.
            _alpaca.LoseAnswer = request => request is { Method: "POST", Path: "/v2/orders" };
            var lookups = 0;
            JObject late = null;
            _alpaca.Before = request =>
            {
                if (request.Path != "/v2/orders:by_client_order_id")
                {
                    return;
                }
                if (++lookups == 1)
                {
                    var id = _alpaca.Orders.Keys.Single();
                    _alpaca.Orders.TryRemove(id, out late);
                }
                else if (late != null)
                {
                    _alpaca.Orders[Guid.Parse((string)late["id"])] = late;
                }
            };
            var order = new StopMarketOrder(Aapl, 10, 195m, DateTime.UtcNow, "v3:attach_stop:ord-10");

            Assert.IsTrue(_brokerage.PlaceOrder(order));

            Assert.AreEqual(OrderStatus.Submitted, _events.Last().Status, $"Alpaca holds the order; Lean says {_events.Last().Message}");
            Assert.AreEqual((string)late["id"], order.BrokerId.Single());
            Assert.AreEqual(2, lookups);
        }

        [Test]
        public void AnOrderAlpacaCannotBeAskedAboutStopsTheAlgorithm()
        {
            // ADR 0012, as the Lead decided for #883: an order whose state is unknown halts the algorithm; it doesn't end Invalid.
            _alpaca.LoseAnswer = request => request is { Method: "POST", Path: "/v2/orders" };
            _alpaca.Fail = request => request.Path == "/v2/orders:by_client_order_id";
            var order = new StopMarketOrder(Aapl, 10, 195m, DateTime.UtcNow, "v3:attach_stop:ord-11");

            Assert.IsTrue(_brokerage.PlaceOrder(order), "Lean keeps the order: a false return would make it Invalid");

            var error = _messages.SingleOrDefault(message => message.Type == BrokerageMessageType.Error);
            Assert.IsNotNull(error, "an Error message stops the algorithm (DefaultBrokerageMessageHandler)");
            Assert.AreEqual("OrderStateUnknown", error.Code);
            CollectionAssert.IsEmpty(_events, "no Invalid: the order may be working at Alpaca");
            Assert.AreEqual(3, Lookups());
            Assert.AreEqual(1, _brokerage.OwnClientOrderIdCount, "the client id is kept, so the order is never taken for an outside one");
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
