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
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using CollectionAssert = NUnit.Framework.Legacy.CollectionAssert;
using StringAssert = NUnit.Framework.Legacy.StringAssert;
using QuantConnect.Orders;
using QuantConnect.Configuration;
using QuantConnect.Tests.Brokerages;
using System.Collections.Generic;
using System.Collections.Concurrent;
using Alpaca.Markets;
using Newtonsoft.Json.Linq;
using QuantConnect.Brokerages.Alpaca.Tests.Models;
using OrderStatus = QuantConnect.Orders.OrderStatus;
using OrderType = Alpaca.Markets.OrderType;

namespace QuantConnect.Brokerages.Alpaca.Tests.SigmaRail
{
    /// <summary>
    /// What Alpaca did with an order while the trade update stream was down reaches Lean after the
    /// brokerage reconnects, before it reports the reconnect (#900 requirements 2 and 5). The tests drop
    /// the stub's stream, change the order at the stub with no trade update, and wait for the reconnect.
    /// </summary>
    [TestFixture, Category("SigmaRailOffline")]
    public class ReconnectTests
    {
        private static readonly Symbol Aapl = Symbol.Create("AAPL", SecurityType.Equity, Market.USA);
        private StubAlpaca _alpaca;
        private OrderProvider _orders;
        private AlpacaBrokerage _brokerage;
        private ConcurrentQueue<object> _seen;
        private ManualResetEventSlim _reconnected;
        private ManualResetEventSlim _disconnected;

        [SetUp]
        public void SetUp()
        {
            _alpaca = new StubAlpaca();
            Config.Reset();
            Config.Set(AlpacaApiAddress.ConfigKey, _alpaca.Address);
            Globals.Reset();
            _orders = new OrderProvider();
            _brokerage = new AlpacaBrokerage("PKSTUBKEY", "stub-secret", null, true, _orders, new SecurityProvider());
            _seen = new ConcurrentQueue<object>();
            _reconnected = new ManualResetEventSlim(false);
            _disconnected = new ManualResetEventSlim(false);
            _brokerage.OrdersStatusChanged += (_, events) =>
            {
                foreach (var orderEvent in events)
                {
                    _seen.Enqueue(orderEvent);
                    // as Lean's transaction handler does
                    _orders.GetOrderById(orderEvent.OrderId).Status = orderEvent.Status;
                }
            };
            // as Lean's transaction handler does with an order placed outside Lean
            _brokerage.NewBrokerageOrderNotification += (_, notification) => _orders.Add(notification.Order);
            _brokerage.Message += (_, message) =>
            {
                _seen.Enqueue(message);
                if (message.Type == BrokerageMessageType.Reconnect)
                {
                    _reconnected.Set();
                }
                if (message.Type == BrokerageMessageType.Disconnect)
                {
                    _disconnected.Set();
                }
            };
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

        private StopMarketOrder PlaceStop(string tag)
        {
            var order = new StopMarketOrder(Aapl, 10, 195m, DateTime.UtcNow, tag);
            _orders.Add(order);
            Assert.IsTrue(_brokerage.PlaceOrder(order));
            Assert.AreEqual(OrderStatus.Submitted, order.Status);
            return order;
        }

        private List<OrderEvent> AfterReconnect(Action whileDown)
        {
            var before = _seen.Count;
            _alpaca.DropStream();
            Assert.IsTrue(_disconnected.Wait(TimeSpan.FromSeconds(10)), "the brokerage saw the stream drop");
            whileDown();
            Assert.IsTrue(_reconnected.Wait(TimeSpan.FromSeconds(30)), "the brokerage reconnected");
            var after = _seen.Skip(before).ToList();
            var reconnect = after.FindIndex(item => item is BrokerageMessageEvent { Type: BrokerageMessageType.Reconnect });
            // only what Lean learns before the reconnect is reported counts as reconciled
            return after.Take(reconnect).OfType<OrderEvent>().ToList();
        }

        [Test]
        public void ACancelSentWhileTheStreamWasDownReachesLean()
        {
            var order = PlaceStop("v3:exit|0123456789ab");
            var id = Guid.Parse(order.BrokerId.Single());

            var events = AfterReconnect(() => _alpaca.Change(id, "canceled"));

            var canceled = events.Single(orderEvent => orderEvent.OrderId == order.Id);
            Assert.AreEqual(OrderStatus.Canceled, canceled.Status);
            Assert.AreEqual(OrderStatus.Canceled, order.Status);
        }

        [Test]
        public void AFillSentWhileTheStreamWasDownIsBooked()
        {
            var order = PlaceStop("v3:attach_stop:ord-1");
            var id = Guid.Parse(order.BrokerId.Single());

            var events = AfterReconnect(() => _alpaca.Change(id, "filled", filledQuantity: "10", averageFillPrice: "195.25"));

            var filled = events.Single(orderEvent => orderEvent.OrderId == order.Id);
            Assert.AreEqual(OrderStatus.Filled, filled.Status);
            Assert.AreEqual(10m, filled.FillQuantity);
            Assert.AreEqual(195.25m, filled.FillPrice);
        }

        [Test]
        public void APartFillThenACancelAreBothBooked()
        {
            var order = PlaceStop("v3:exit|abcdef012345");
            var id = Guid.Parse(order.BrokerId.Single());

            var events = AfterReconnect(() => _alpaca.Change(id, "canceled", filledQuantity: "4", averageFillPrice: "195.5"))
                .Where(orderEvent => orderEvent.OrderId == order.Id).ToList();

            Assert.AreEqual(2, events.Count);
            Assert.AreEqual(OrderStatus.PartiallyFilled, events[0].Status);
            Assert.AreEqual(4m, events[0].FillQuantity);
            Assert.AreEqual(195.5m, events[0].FillPrice);
            Assert.AreEqual(OrderStatus.Canceled, events[1].Status);
        }

        [Test]
        public void AReplacedStopCanceledWhileDownIsReportedOnItsLeanOrder()
        {
            var order = PlaceStop("v3:attach_stop:ord-2");
            Assert.IsTrue(_brokerage.UpdateOrder(order));
            var replacing = Guid.Parse(order.BrokerId.Last());
            Assert.AreEqual(2, order.BrokerId.Count);

            var events = AfterReconnect(() => _alpaca.Change(replacing, "canceled"))
                .Where(orderEvent => orderEvent.OrderId == order.Id).ToList();

            Assert.AreEqual(OrderStatus.UpdateSubmitted, events.First().Status, "the replace Alpaca confirmed while the stream was down");
            Assert.AreEqual(OrderStatus.Canceled, events.Last().Status);
        }

        [Test]
        public void AFillTheStreamAlreadyBookedIsNotBookedAgain()
        {
            var order = PlaceStop("v3:exit|00000000000a");
            var id = Guid.Parse(order.BrokerId.Single());
            _alpaca.Change(id, "partially_filled", filledQuantity: "4", averageFillPrice: "195.5");
            // the stream's own updates, booked before it drops
            _brokerage.HandleTradeUpdate(new TestTradeUpdate(TradeEvent.New, null, StubOrder(_alpaca.Orders[id], "0")));
            _brokerage.HandleTradeUpdate(new TestTradeUpdate(TradeEvent.PartialFill, Guid.NewGuid(), StubOrder(_alpaca.Orders[id], "4")) { Price = 195.5m });

            var events = AfterReconnect(() => _alpaca.Change(id, "canceled"))
                .Where(orderEvent => orderEvent.OrderId == order.Id).ToList();

            Assert.AreEqual(1, events.Count, "only the cancel");
            Assert.AreEqual(OrderStatus.Canceled, events[0].Status);
        }

        [Test]
        public void AnOrderPlacedOutsideLeanWhileDownIsReported()
        {
            var id = Guid.NewGuid();
            var events = AfterReconnect(() => _alpaca.Orders[id] = StubAlpaca.Order(id, "manual-1", "AAPL", "5", "sell", "limit", limitPrice: "210"));

            var submitted = events.Single();
            Assert.AreEqual(OrderStatus.Submitted, submitted.Status);
            var order = _orders.GetOrderById(submitted.OrderId);
            Assert.AreEqual(id.ToString(), order.BrokerId.Single());
            Assert.AreEqual(-5m, order.Quantity);
        }

        private static TestOrder StubOrder(JObject order, string filled) => new(Guid.Parse((string)order["id"]), decimal.Parse(filled), (string)order["side"] == "buy" ? OrderSide.Buy : OrderSide.Sell)
        {
            Quantity = decimal.Parse((string)order["qty"]),
            AverageFillPrice = 195.5m,
            OrderType = OrderType.Stop,
        };

        [Test]
        public void AnOrderPlacedDuringTheOutageIsOneLeanOrder()
        {
            // the order reaches Alpaca before the reconcile lists the open orders, and its answer comes after
            _alpaca.DelayAfter = request => request.Method == "POST" ? TimeSpan.FromSeconds(2) : TimeSpan.Zero;
            _alpaca.DelayBefore = request => request is { Method: "GET", Path: "/v2/orders" } ? TimeSpan.FromMilliseconds(500) : TimeSpan.Zero;
            var order = new StopMarketOrder(Aapl, 10, 195m, DateTime.UtcNow, "v3:exit|0000000000ff");
            _orders.Add(order);
            Task<bool> placing = null;

            AfterReconnect(() => placing = Task.Run(() => _brokerage.PlaceOrder(order)));
            Assert.IsTrue(placing.Wait(TimeSpan.FromSeconds(30)), "the held order was placed");

            Assert.AreEqual(1, _alpaca.Orders.Count, "one order reached Alpaca");
            var id = _alpaca.Orders.Keys.Single().ToString();
            Assert.AreEqual(id, order.BrokerId.Single());
            var holders = _orders.GetOrdersByBrokerageId(id).Select(leanOrder => leanOrder.Id).ToList();
            Assert.AreEqual(new List<int> { order.Id }, holders, $"one Lean order holds the Alpaca order; held by {string.Join(", ", holders)}");
            Assert.AreEqual(1, _orders.GetOrders(_ => true).Count());
        }

        private Task<bool> PlaceWithSlowAnswer(StopMarketOrder order)
        {
            // Alpaca takes the order at once and answers 8 seconds later; the stream drops meanwhile
            _alpaca.DelayAfter = request => request.Method == "POST" ? TimeSpan.FromSeconds(8) : TimeSpan.Zero;
            _orders.Add(order);
            var placing = Task.Run(() => _brokerage.PlaceOrder(order));
            Assert.IsTrue(SpinWait.SpinUntil(() => !_alpaca.Orders.IsEmpty, TimeSpan.FromSeconds(10)), "the order reached Alpaca");
            return placing;
        }

        [Test]
        public void AnOrderInFlightAtTheDropIsOneLeanOrder()
        {
            var order = new StopMarketOrder(Aapl, 10, 195m, DateTime.UtcNow, "v3:exit|0000000000a1");
            var placing = PlaceWithSlowAnswer(order);

            AfterReconnect(() => { });
            Assert.IsTrue(placing.Wait(TimeSpan.FromSeconds(30)), "the order call finished");

            var id = _alpaca.Orders.Keys.Single().ToString();
            var holders = _orders.GetOrdersByBrokerageId(id).Select(leanOrder => leanOrder.Id).ToList();
            Assert.AreEqual(new List<int> { order.Id }, holders, $"one Lean order holds the Alpaca order; held by {string.Join(", ", holders)}");
            Assert.AreEqual(1, _orders.GetOrders(_ => true).Count());
            Assert.AreEqual(OrderStatus.Submitted, order.Status);
        }

        [Test]
        public void AnOrderInFlightAtTheDropGetsTheFillAlpacaMadeWhileDown()
        {
            var order = new StopMarketOrder(Aapl, 10, 195m, DateTime.UtcNow, "v3:exit|0000000000a2");
            var placing = PlaceWithSlowAnswer(order);
            var id = _alpaca.Orders.Keys.Single();

            AfterReconnect(() => _alpaca.Change(id, "filled", filledQuantity: "10", averageFillPrice: "195.25"));
            Assert.IsTrue(placing.Wait(TimeSpan.FromSeconds(30)), "the order call finished");

            Assert.IsTrue(SpinWait.SpinUntil(() => order.Status == OrderStatus.Filled, TimeSpan.FromSeconds(10)), $"the fill was booked; the order is {order.Status}");
            var fill = _seen.OfType<OrderEvent>().Single(orderEvent => orderEvent.OrderId == order.Id && orderEvent.Status == OrderStatus.Filled);
            Assert.AreEqual(10m, fill.FillQuantity);
            Assert.AreEqual(195.25m, fill.FillPrice);
        }

        [Test]
        public void ADropDuringTheReconcileIsNotReportedAsAReconnect()
        {
            var connectedAtReconnect = new ConcurrentQueue<bool>();
            _brokerage.Message += (_, message) =>
            {
                if (message.Type == BrokerageMessageType.Reconnect)
                {
                    connectedAtReconnect.Enqueue(_brokerage.IsConnected);
                }
            };
            var armed = 0;
            _alpaca.DropStream();
            Assert.IsTrue(_disconnected.Wait(TimeSpan.FromSeconds(10)), "the brokerage saw the stream drop");
            // the reconnect's reconcile lists the open orders: the stream drops again while it does
            _alpaca.DelayBefore = request =>
            {
                if (request is { Method: "GET", Path: "/v2/orders" } && Interlocked.Exchange(ref armed, 1) == 0)
                {
                    _alpaca.DropStream();
                    return TimeSpan.FromSeconds(2);
                }
                return TimeSpan.Zero;
            };

            Assert.IsTrue(_reconnected.Wait(TimeSpan.FromSeconds(60)), "the brokerage reconnected");

            // Lean passes on only changes of state, so the second drop sends no Disconnect: a Reconnect sent while the
            // stream is down would end Lean's recovery window with the stream still down
            Assert.IsTrue(connectedAtReconnect.First(), "the reconnect is reported only while the stream is up");
        }

        [Test]
        public void AHeldOrderThatTimesOutEndsInvalid()
        {
            var working = PlaceStop("v3:attach_stop:ord-6");
            _brokerage.OrderStreamWaitTimeout = TimeSpan.FromSeconds(2);
            _alpaca.RefuseStream = true;
            _alpaca.DropStream();
            Assert.IsTrue(_disconnected.Wait(TimeSpan.FromSeconds(10)), "the brokerage saw the stream drop");
            var order = new StopMarketOrder(Aapl, 5, 190m, DateTime.UtcNow, "v3:exit|0000000000a3");
            _orders.Add(order);

            _brokerage.PlaceOrder(order);
            Assert.IsFalse(_brokerage.CancelOrder(working));

            Assert.AreEqual(OrderStatus.Invalid, order.Status);
            Assert.AreEqual(1, _alpaca.Orders.Count, "nothing more reached Alpaca");
            Assert.AreEqual(OrderStatus.Submitted, working.Status);
        }

        [Test]
        public void AClosedOrderLeavesNoClientOrderIdBehind()
        {
            var order = PlaceStop("v3:attach_stop:ord-9");
            Assert.AreEqual(1, _brokerage.OwnClientOrderIdCount);
            var id = Guid.Parse(order.BrokerId.Single());

            // the stream's own updates, with no drop
            _brokerage.HandleTradeUpdate(new TestTradeUpdate(TradeEvent.New, null, StubOrder(_alpaca.Orders[id], "0")));
            _brokerage.HandleTradeUpdate(new TestTradeUpdate(TradeEvent.Canceled, null, StubOrder(_alpaca.Orders[id], "0")));

            Assert.AreEqual(OrderStatus.Canceled, order.Status);
            Assert.AreEqual(0, _brokerage.OwnClientOrderIdCount);
        }

        [Test]
        public void AnOrderDoneForTheDayStaysWorking()
        {
            var order = PlaceStop("v3:attach_stop:ord-5");
            var id = Guid.Parse(order.BrokerId.Single());

            var events = AfterReconnect(() => _alpaca.Change(id, "done_for_day"));

            CollectionAssert.IsEmpty(events.Where(orderEvent => orderEvent.OrderId == order.Id));
            Assert.AreEqual(OrderStatus.Submitted, order.Status);
        }

        [Test]
        public void AFailedReadIsTriedAgainBeforeTheReconnectIsReported()
        {
            var order = PlaceStop("v3:exit|0000000000ee");
            var id = Guid.Parse(order.BrokerId.Single());
            var failures = 2;

            var events = AfterReconnect(() =>
            {
                _alpaca.Change(id, "canceled");
                _alpaca.Fail = request => request.Method == "GET" && request.Path == $"/v2/orders/{id}" && Interlocked.Decrement(ref failures) >= 0;
            });

            Assert.AreEqual(OrderStatus.Canceled, events.Single(orderEvent => orderEvent.OrderId == order.Id).Status);
        }

        [Test]
        public void WhileAlpacaCannotListTheOrdersTheReconnectIsNotReported()
        {
            var order = PlaceStop("v3:exit|0000000000dd");
            var id = Guid.Parse(order.BrokerId.Single());
            var unreadable = true;
            _alpaca.Fail = request => Volatile.Read(ref unreadable) && request is { Method: "GET", Path: "/v2/orders" };
            _alpaca.DropStream();
            Assert.IsTrue(_disconnected.Wait(TimeSpan.FromSeconds(10)), "the brokerage saw the stream drop");
            _alpaca.Change(id, "canceled");

            Assert.IsFalse(_reconnected.Wait(TimeSpan.FromSeconds(12)), "no reconnect is reported while the open orders can't be listed");
            Volatile.Write(ref unreadable, false);

            Assert.IsTrue(_reconnected.Wait(TimeSpan.FromSeconds(60)), "the reconnect is reported once they can");
            Assert.AreEqual(OrderStatus.Canceled, order.Status);
        }

        [Test]
        public void AnOrderThatCannotBeReadDoesNotHoldTheReconnect()
        {
            var order = PlaceStop("v3:exit|0000000000de");
            var id = Guid.Parse(order.BrokerId.Single());
            _alpaca.Fail = request => request.Method == "GET" && request.Path == $"/v2/orders/{id}";

            AfterReconnect(() => { });

            Assert.AreEqual(OrderStatus.Submitted, order.Status);
            var warning = _seen.OfType<BrokerageMessageEvent>().Last(message => message.Type == BrokerageMessageType.Warning);
            StringAssert.Contains($"order {order.Id}", warning.Message);
        }

        [Test]
        public void AnOrderStillWorkingGetsNoEvent()
        {
            var order = PlaceStop("v3:attach_stop:ord-3");

            var events = AfterReconnect(() => { });

            CollectionAssert.IsEmpty(events.Where(orderEvent => orderEvent.OrderId == order.Id));
            Assert.AreEqual(OrderStatus.Submitted, order.Status);
        }
    }
}
