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
using CollectionAssert = NUnit.Framework.Legacy.CollectionAssert;
using QuantConnect.Orders;
using Newtonsoft.Json.Linq;
using QuantConnect.Configuration;
using QuantConnect.Tests.Brokerages;

namespace QuantConnect.Brokerages.Alpaca.Tests.SigmaRail
{
    /// <summary>
    /// Open orders come back from Alpaca with their Lean tags (#900 requirement 2), and exactly as Alpaca holds
    /// them at each read (#900 requirement 5).
    /// </summary>
    [TestFixture, Category("SigmaRailOffline")]
    public class OpenOrdersTests
    {
        private static readonly Symbol Aapl = Symbol.Create("AAPL", SecurityType.Equity, Market.USA);
        private StubAlpaca _alpaca;
        private AlpacaBrokerage _brokerage;

        [SetUp]
        public void SetUp()
        {
            _alpaca = new StubAlpaca();
            Config.Reset();
            Config.Set(AlpacaApiAddress.ConfigKey, _alpaca.Address);
            Globals.Reset();
            _brokerage = new AlpacaBrokerage("PKSTUBKEY", "stub-secret", null, true, new OrderProvider(), new SecurityProvider());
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

        private static JObject Stop(Guid id, string clientOrderId, string status = "new", string filled = "0")
        {
            return StubAlpaca.Order(id, clientOrderId, "AAPL", "10", "sell", "stop", timeInForce: "gtc", stopPrice: "95",
                status: status, filledQuantity: filled);
        }

        [Test]
        public void AnOpenOrderGetsBackTheTagItsClientOrderIdCarries()
        {
            var id = Guid.NewGuid();
            _alpaca.OpenOrders = () => [Stop(id, "v3:attach_stop:ord-1|0123456789ab")];

            var order = _brokerage.GetOpenOrders().Single();

            Assert.IsInstanceOf<StopMarketOrder>(order);
            Assert.AreEqual("v3:attach_stop:ord-1", order.Tag);
            Assert.AreEqual(-10m, order.Quantity);
            Assert.AreEqual(95m, ((StopMarketOrder)order).StopPrice);
            CollectionAssert.AreEqual(new[] { id.ToString() }, order.BrokerId);
        }

        [Test]
        public void AnOrderPlacedOutsideLeanHasNoTag()
        {
            _alpaca.OpenOrders = () => [Stop(Guid.NewGuid(), Guid.NewGuid().ToString())];

            Assert.AreEqual(string.Empty, _brokerage.GetOpenOrders().Single().Tag);
        }

        [Test]
        public void APlacedAndReplacedOrderComesBackWithItsTagUnderTheReplacingId()
        {
            var order = new StopMarketOrder(Aapl, 10, 195m, DateTime.UtcNow, "v3:attach_stop:ord-2");
            Assert.IsTrue(_brokerage.PlaceOrder(order));
            Assert.IsTrue(_brokerage.UpdateOrder(order));

            var restored = _brokerage.GetOpenOrders().Single();

            Assert.AreEqual("v3:attach_stop:ord-2", restored.Tag);
            Assert.AreEqual(order.BrokerId.Last(), restored.BrokerId.Single(), "the open order is the replacing one");
        }

        [Test]
        public void OpenOrdersMatchWhatAlpacaHoldsAtEachRead()
        {
            var stop = Guid.NewGuid();
            var sale = Guid.NewGuid();
            _alpaca.OpenOrders = () => [Stop(stop, "v3:attach_stop:ord-3|0123456789ab"), Stop(sale, "v3:exit|abcdef012345")];

            var first = _brokerage.GetOpenOrders();
            CollectionAssert.AreEquivalent(new[] { stop.ToString(), sale.ToString() }, first.Select(order => order.BrokerId.Single()));
            Assert.IsTrue(first.All(order => order.Status == OrderStatus.Submitted));

            // the sale's remainder was canceled while the stream was down, and the stop partly filled
            _alpaca.OpenOrders = () => [Stop(stop, "v3:attach_stop:ord-3|0123456789ab", status: "partially_filled", filled: "4")];

            var second = _brokerage.GetOpenOrders().Single();
            Assert.AreEqual(stop.ToString(), second.BrokerId.Single());
            Assert.AreEqual(OrderStatus.PartiallyFilled, second.Status);
            Assert.AreEqual("v3:attach_stop:ord-3", second.Tag);

            _alpaca.OpenOrders = () => [];
            CollectionAssert.IsEmpty(_brokerage.GetOpenOrders());
        }
    }
}
