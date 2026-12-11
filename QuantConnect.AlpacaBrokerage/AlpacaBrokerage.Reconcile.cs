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
using Alpaca.Markets;
using QuantConnect.Util;
using QuantConnect.Orders;
using QuantConnect.Logging;
using System.Collections.Generic;
using System.Collections.Concurrent;
using AlpacaMarket = Alpaca.Markets;

namespace QuantConnect.Brokerages.Alpaca
{
    /// <summary>
    /// SigmaRail: brings Lean's open orders up to date with Alpaca after the order stream reconnects
    /// (SigmaRail/sigmarail#900 requirements 2 and 5).
    /// </summary>
    public partial class AlpacaBrokerage
    {
        /// <summary>
        /// The Alpaca ids of the orders whose replace Lean was told of, by a trade update or by a reconcile
        /// </summary>
        private readonly ConcurrentDictionary<Guid, bool> _reportedReplaces = new();

        /// <summary>
        /// How many times a reconcile is tried before the reconnect is given up and tried again by the reconnection loop
        /// </summary>
        private const int ReconcileAttempts = 3;

        /// <summary>
        /// Holds order operations from the moment the order stream drops until Lean's open orders are brought up to date
        /// with Alpaca. The stream's own ready event is set as soon as it authorizes, before the reconcile runs: an order
        /// placed then could reach Alpaca before the reconcile lists the open orders, and be reported a second time as an
        /// order placed outside Lean, since its brokerage id is added only once Alpaca answers.
        /// </summary>
        private readonly ManualResetEventSlim _ordersReconciledEvent = new(initialState: true);

        /// <summary>
        /// The trade updates Alpaca sent while the order stream was down are lost: Alpaca does not send them again. Lean calls
        /// <see cref="GetOpenOrders"/> only at start, so without this an order Alpaca canceled or filled meanwhile would stay
        /// working in Lean until the next restart.
        ///
        /// Each order Lean holds as open is read back from Alpaca by its ids, and what changed is replayed through
        /// <see cref="HandleTradeUpdate"/> as the trade update Alpaca would have sent, so it is booked as a live update is:
        /// a replace Alpaca confirmed, the fills not yet booked, then a cancel, expiry or rejection. An open order at Alpaca
        /// that Lean does not hold is reported as an order placed outside Lean, as the stream reports one.
        /// Runs with the stream's updates and Lean's order operations held, after a reconnect and before the reconnect is
        /// reported. A failed read is tried again, up to <see cref="ReconcileAttempts"/> times; a replay already made is not
        /// made again. The legs of a combo share one Alpaca order and are left to the stream.
        /// </summary>
        /// <returns>True when Lean's open orders are up to date with Alpaca; false when Alpaca could not be read.</returns>
        internal bool ReconcileOrders()
        {
            if (_orderProvider == null)
            {
                // a data queue handler has no orders
                return true;
            }

            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    var done = false;
                    ExecuteWhenReconnectedAndStreamLocked(nameof(ReconcileOrders), () =>
                    {
                        ReconcileOpenOrders();
                        done = true;
                    }, afterReconcile: false);
                    return done;
                }
                catch (Exception ex)
                {
                    var tryAgain = attempt < ReconcileAttempts;
                    OnMessage(new BrokerageMessageEvent(BrokerageMessageType.Warning, "ReconcileFailed",
                        $"Could not bring the open orders up to date with Alpaca after the reconnect (attempt {attempt} of {ReconcileAttempts}): {ex.Message}"));
                    if (!tryAgain || _cancellationTokenSource.Token.WaitHandle.WaitOne(TimeSpan.FromSeconds(attempt)))
                    {
                        return false;
                    }
                }
            }
        }

        private void ReconcileOpenOrders()
        {
            foreach (var leanOrder in _orderProvider.GetOpenOrders())
            {
                if (leanOrder.GroupOrderManager != null || leanOrder.BrokerId.Count == 0)
                {
                    continue;
                }
                ReconcileOrder(leanOrder);
            }

            var openAtAlpaca = _tradingClient.ListOrdersAsync(new ListOrdersRequest
            {
                OrderStatusFilter = OrderStatusFilter.Open,
                LimitOrderNumber = 500
            }).SynchronouslyAwaitTaskResult();
            foreach (var brokerageOrder in openAtAlpaca)
            {
                var known = _orderProvider.GetOrdersByBrokerageId(brokerageOrder.OrderId.ToString());
                if (known == null || known.Count == 0)
                {
                    HandleTradeUpdate(new ReconciledTradeUpdate(TradeEvent.New, brokerageOrder));
                }
            }
        }

        private void ReconcileOrder(Order leanOrder)
        {
            var brokerageOrderIds = leanOrder.BrokerId.ToList();
            for (var i = 0; i < brokerageOrderIds.Count; i++)
            {
                var brokerageOrder = _tradingClient.GetOrderAsync(Guid.Parse(brokerageOrderIds[i])).SynchronouslyAwaitTaskResult();
                var isCurrent = i == brokerageOrderIds.Count - 1;

                if (brokerageOrder.OrderStatus == AlpacaMarket.OrderStatus.Replaced)
                {
                    ReplayFills(brokerageOrder);
                    if (!_reportedReplaces.ContainsKey(brokerageOrder.OrderId))
                    {
                        Replay(TradeEvent.Replaced, brokerageOrder);
                    }
                    if (isCurrent && brokerageOrder.ReplacedByOrderId.HasValue)
                    {
                        // replaced outside Lean while the stream was down: follow it to the order that replaced it
                        brokerageOrderIds.Add(brokerageOrder.ReplacedByOrderId.Value.ToString());
                    }
                    continue;
                }
                if (!isCurrent)
                {
                    continue;
                }

                switch (brokerageOrder.OrderStatus)
                {
                    case AlpacaMarket.OrderStatus.Filled:
                    case AlpacaMarket.OrderStatus.Fill:
                        Replay(TradeEvent.Fill, brokerageOrder, _cumulativeFilledQuantities.PeekFill(brokerageOrder).Price);
                        break;
                    case AlpacaMarket.OrderStatus.Canceled:
                        ReplayFills(brokerageOrder);
                        Replay(TradeEvent.Canceled, brokerageOrder);
                        break;
                    case AlpacaMarket.OrderStatus.Expired:
                        ReplayFills(brokerageOrder);
                        Replay(TradeEvent.Expired, brokerageOrder);
                        break;
                    case AlpacaMarket.OrderStatus.Rejected:
                        Replay(TradeEvent.Rejected, brokerageOrder);
                        break;
                    default:
                        // still working, done for the day included (Alpaca works it again the next session, and the stream
                        // sends nothing final for it): only fills can have been missed
                        ReplayFills(brokerageOrder);
                        break;
                }
            }
        }

        /// <summary>
        /// Books what Alpaca filled on the order that Lean has not booked yet, as one partial fill at its average price
        /// </summary>
        private void ReplayFills(IOrder brokerageOrder)
        {
            var (quantity, price) = _cumulativeFilledQuantities.PeekFill(brokerageOrder);
            if (quantity == 0)
            {
                return;
            }
            Register(brokerageOrder);
            HandleTradeUpdate(new ReconciledTradeUpdate(TradeEvent.PartialFill, brokerageOrder) { ExecutionId = Guid.NewGuid(), Price = price });
        }

        private void Replay(TradeEvent tradeEvent, IOrder brokerageOrder, decimal? price = null)
        {
            Register(brokerageOrder);
            HandleTradeUpdate(new ReconciledTradeUpdate(tradeEvent, brokerageOrder) { Price = price });
        }

        /// <summary>
        /// <see cref="HandleTradeUpdate"/> books a final update only for an order it has registered, which happens when its
        /// "new" update arrives; that one may have been lost too
        /// </summary>
        private void Register(IOrder brokerageOrder)
        {
            _duplicationExecutionOrderIdByBrokerageOrderId.TryAdd(brokerageOrder.OrderId, []);
        }

        /// <summary>
        /// A trade update made from an order read back from Alpaca
        /// </summary>
        private sealed record ReconciledTradeUpdate(TradeEvent Event, IOrder Order) : ITradeUpdate
        {
            public Guid? ExecutionId { get; init; }
            public decimal? Price { get; init; }
            public decimal? PositionQuantity => null;
            public long? PositionIntegerQuantity => null;
            public decimal? TradeQuantity => null;
            public long? TradeIntegerQuantity => null;
            public DateTime? TimestampUtc => Order.UpdatedAtUtc ?? DateTime.UtcNow;
        }
    }
}
