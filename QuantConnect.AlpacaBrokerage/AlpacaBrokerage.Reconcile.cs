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
        /// How long an order operation waits for the order stream to come back before it gives up
        /// </summary>
        internal TimeSpan OrderStreamWaitTimeout { get; set; } = TimeSpan.FromMinutes(10);

        /// <summary>
        /// How many times a reconcile is tried before the reconnect is given up and tried again by the reconnection loop
        /// </summary>
        private const int ReconcileAttempts = 3;

        /// <summary>
        /// The Lean order of each client_order_id the brokerage sent, recorded before the request goes out. Every order and
        /// replace Lean sends carries one (<see cref="AlpacaClientOrderId"/>), so the reconcile knows Lean's own orders by
        /// identity, whatever the timing: an order whose request is still in flight has no brokerage id yet, and would
        /// otherwise be taken for an order placed outside Lean. An entry goes when its Lean order closes.
        /// </summary>
        private readonly ConcurrentDictionary<string, Order> _ownClientOrderIds = new();

        /// <summary>
        /// How many times the order stream has dropped. An order call compares it before and after: a drop in between may
        /// have lost its order's trade updates. The reconnect is reported only if no drop came during its reconcile.
        /// </summary>
        private long _orderStreamDrops;

        /// <summary>
        /// One replay at a time, so the reconnect's reconcile and an order call reading its order back never book one update twice
        /// </summary>
        private readonly object _replayLock = new();

        private long OrderStreamDrops => Interlocked.Read(ref _orderStreamDrops);

        /// <summary>
        /// How many client_order_ids are recorded, for tests
        /// </summary>
        internal int OwnClientOrderIdCount => _ownClientOrderIds.Count;

        /// <summary>
        /// Drops the client_order_ids of Lean orders that closed with these events
        /// </summary>
        protected override void OnOrderEvents(List<OrderEvent> orderEvents)
        {
            base.OnOrderEvents(orderEvents);
            foreach (var orderEvent in orderEvents)
            {
                if (orderEvent.Status.IsClosed())
                {
                    foreach (var entry in _ownClientOrderIds.Where(entry => entry.Value.Id == orderEvent.OrderId).ToList())
                    {
                        _ownClientOrderIds.TryRemove(entry.Key, out _);
                    }
                }
            }
        }

        /// <summary>
        /// Sends a new order. When the request fails, Alpaca may still have taken it: the answer can be lost on the way back,
        /// or the client's retry refused as a repeated client_order_id. So the order is looked up by its client_order_id,
        /// and Alpaca's order is returned if it has one; only if it hasn't does the original error stand. A refusal
        /// (<see cref="IsRefusal"/>) is looked up too, since it may be of the client's resend of a request Alpaca took, but
        /// without the wait for a slow request, and a lookup that fails after it ends the order Invalid rather than stopping
        /// the algorithm over an order Alpaca most likely refused (#916).
        /// </summary>
        private IOrder PostOrderOrFindIt(OrderBase orderRequest)
        {
            try
            {
                return _tradingClient.PostOrderAsync(orderRequest).SynchronouslyAwaitTaskResult();
            }
            catch (Exception ex) when (!string.IsNullOrEmpty(orderRequest.ClientOrderId))
            {
                var sent = FindByClientOrderId(orderRequest.ClientOrderId, ex, refused: IsRefusal(ex));
                if (sent == null)
                {
                    throw;
                }
                Log.Trace($"{nameof(AlpacaBrokerage)}.{nameof(PostOrderOrFindIt)}: the request for {orderRequest.ClientOrderId} failed ({ex.Message}), but Alpaca holds it as {sent.OrderId}");
                return sent;
            }
        }

        /// <summary>
        /// Whether a failed order request is Alpaca refusing it: a 4xx answer (a 422 or 403, say), but not a 408 (the request
        /// timed out) or a 429 (too many requests, which the client resends). A refusal doesn't prove Alpaca hasn't the order:
        /// the client resends a request whose answer it lost after a timed-out socket or a 503, and Alpaca refuses the resend
        /// as a repeated client_order_id although it took the first. Its words for that aren't relied on.
        /// </summary>
        internal static bool IsRefusal(Exception requestError)
        {
            return requestError is RestClientErrorException refusal
                && (int?)refusal.HttpStatusCode is >= 400 and < 500 and not 408 and not 429;
        }

        /// <summary>
        /// How long a not-found answer waits before Alpaca is asked again: a slow request may still land
        /// </summary>
        internal TimeSpan NotFoundRecheckDelay { get; set; } = TimeSpan.FromSeconds(2);

        /// <summary>
        /// Alpaca's order with this client_order_id, or null when Alpaca has none: it answered not-found twice, a pause apart,
        /// so a slow request has had time to land. A failed lookup is tried three times. If Alpaca still can't be asked, the
        /// order's state is unknown: as ADR 0012 does for unknown state, the algorithm is stopped (an Error message, which
        /// LEAN's DefaultBrokerageMessageHandler turns into a runtime error) and <see cref="OrderStateUnknownException"/> is
        /// thrown. The order doesn't end Invalid, and its client_order_id is kept, so it is never taken for an outside order.
        /// After a <paramref name="refused"/> request one not-found answer stands, and if Alpaca can't be asked the order
        /// ends Invalid with a warning (<c>OrderRefusedUnconfirmed</c>), so a refusal never stops the algorithm (#916).
        /// </summary>
        private IOrder FindByClientOrderId(string clientOrderId, Exception requestError, bool refused)
        {
            var notFound = 0;
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    return _tradingClient.GetOrderAsync(clientOrderId).SynchronouslyAwaitTaskResult();
                }
                catch (RestClientErrorException ex) when (ex.HttpStatusCode == System.Net.HttpStatusCode.NotFound)
                {
                    if (refused || ++notFound == 2)
                    {
                        return null;
                    }
                    _cancellationTokenSource.Token.WaitHandle.WaitOne(NotFoundRecheckDelay);
                    attempt--; // a not-found answer isn't a failed lookup
                }
                catch (Exception ex) when (attempt < 3)
                {
                    Log.Trace($"{nameof(AlpacaBrokerage)}.{nameof(FindByClientOrderId)}: {clientOrderId}: {ex.Message}");
                    _cancellationTokenSource.Token.WaitHandle.WaitOne(TimeSpan.FromSeconds(attempt));
                }
                catch (Exception ex) when (refused)
                {
                    OnMessage(new BrokerageMessageEvent(BrokerageMessageType.Warning, "OrderRefusedUnconfirmed",
                        $"Alpaca refused the order {clientOrderId} ({requestError.Message}) and could not be asked whether it " +
                        $"holds it after all ({ex.Message}); it ends Invalid. If Alpaca took it, the reconcile after the order stream's " +
                        "next reconnect reports it as an order placed outside Lean."));
                    return null;
                }
                catch (Exception ex)
                {
                    var message = $"The order request failed ({requestError.Message}) and Alpaca could not be asked whether it took " +
                        $"the order {clientOrderId} ({ex.Message}); it may be working at Alpaca, so the algorithm stops.";
                    OnMessage(new BrokerageMessageEvent(BrokerageMessageType.Error, "OrderStateUnknown", message));
                    throw new OrderStateUnknownException(message, requestError);
                }
            }
        }

        /// <summary>
        /// An order request failed and Alpaca could not be asked whether it took the order. The algorithm has been stopped;
        /// the order is left as it is, neither Invalid nor forgotten.
        /// </summary>
        internal sealed class OrderStateUnknownException : Exception
        {
            public OrderStateUnknownException(string message, Exception inner) : base(message, inner)
            {
            }
        }

        /// <summary>
        /// Records the client_order_id of a request about to be sent for the Lean order
        /// </summary>
        private void RememberClientOrderId(string clientOrderId, Order leanOrder)
        {
            if (!string.IsNullOrEmpty(clientOrderId))
            {
                _ownClientOrderIds[clientOrderId] = leanOrder;
            }
        }

        /// <summary>
        /// Reads the orders back from Alpaca when the order stream dropped while their call was in flight: their trade
        /// updates may be lost, and the reconnect's reconcile may have run before the call added their brokerage ids
        /// </summary>
        private void ReconcileIfStreamDropped(long dropsAtStart, IEnumerable<Order> leanOrders)
        {
            if (OrderStreamDrops == dropsAtStart)
            {
                return;
            }
            foreach (var leanOrder in leanOrders)
            {
                try
                {
                    ReconcileOrder(leanOrder);
                }
                catch (Exception ex)
                {
                    OnMessage(new BrokerageMessageEvent(BrokerageMessageType.Warning, "ReconcileFailed",
                        $"The order stream dropped while the order {leanOrder.Id} was sent, and it could not be read back from Alpaca: {ex.Message}"));
                }
            }
        }

        /// <summary>
        /// The trade updates Alpaca sent while the order stream was down are lost: Alpaca does not send them again. Lean calls
        /// <see cref="GetOpenOrders"/> only at start, so without this an order Alpaca canceled or filled meanwhile would stay
        /// working in Lean until the next restart.
        ///
        /// Each order Lean holds as open is read back from Alpaca by its ids, and what changed is replayed through
        /// <see cref="HandleTradeUpdate"/> as the trade update Alpaca would have sent, so it is booked as a live update is:
        /// a replace Alpaca confirmed, the fills not yet booked, then a cancel, expiry or rejection. An open order at Alpaca
        /// that Lean does not hold is reported as an order placed outside Lean, as the stream reports one, unless its
        /// client_order_id is one Lean sent for an order still open: that order's call is in flight, and the call itself
        /// reads its order back when it ends (<see cref="ReconcileIfStreamDropped"/>).
        /// Runs after a reconnect and before the reconnect is reported, with the stream's updates held. Order calls go on
        /// meanwhile: Lean's own orders are known by identity, not by timing. A failed pass is tried again, up to
        /// <see cref="ReconcileAttempts"/> times; on the last, an order that can't be read is named in a warning and left
        /// as it is, so one order can't hold the reconnect. A replay already made is not made again. The legs of a combo
        /// share one Alpaca order and are left to the stream.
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
                    var lastAttempt = attempt == ReconcileAttempts;
                    // no wait: a stream down again is the reconnection loop's to handle
                    return ExecuteWhenReconnectedAndStreamLocked(nameof(ReconcileOrders), () => ReconcileOpenOrders(lastAttempt), wait: false);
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

        private void ReconcileOpenOrders(bool lastAttempt)
        {
            foreach (var entry in _ownClientOrderIds.Where(entry => entry.Value.Status.IsClosed()).ToList())
            {
                _ownClientOrderIds.TryRemove(entry.Key, out _);
            }

            foreach (var leanOrder in _orderProvider.GetOpenOrders())
            {
                if (leanOrder.GroupOrderManager != null || leanOrder.BrokerId.Count == 0)
                {
                    continue;
                }
                try
                {
                    ReconcileOrder(leanOrder);
                }
                catch (Exception ex) when (lastAttempt)
                {
                    OnMessage(new BrokerageMessageEvent(BrokerageMessageType.Warning, "ReconcileFailed",
                        $"Could not read the order {leanOrder.Id} back from Alpaca after the reconnect; it is left as Lean has it: {ex.Message}"));
                }
            }

            var openAtAlpaca = _tradingClient.ListOrdersAsync(new ListOrdersRequest
            {
                OrderStatusFilter = OrderStatusFilter.Open,
                LimitOrderNumber = 500
            }).SynchronouslyAwaitTaskResult();
            foreach (var brokerageOrder in openAtAlpaca)
            {
                var known = _orderProvider.GetOrdersByBrokerageId(brokerageOrder.OrderId.ToString());
                if (known != null && known.Count != 0)
                {
                    continue;
                }
                if (brokerageOrder.ClientOrderId != null && _ownClientOrderIds.TryGetValue(brokerageOrder.ClientOrderId, out var own)
                    && !own.Status.IsClosed())
                {
                    // Lean's own order, its call still in flight: the call adds the brokerage id and reads it back
                    Log.Trace($"{nameof(AlpacaBrokerage)}.{nameof(ReconcileOrders)}: {brokerageOrder.OrderId} is the order {own.Id} in flight");
                    continue;
                }
                lock (_replayLock)
                {
                    HandleTradeUpdate(new ReconciledTradeUpdate(TradeEvent.New, brokerageOrder));
                }
            }
        }

        private void ReconcileOrder(Order leanOrder)
        {
            lock (_replayLock)
            {
                ReconcileOrderLocked(leanOrder);
            }
        }

        private void ReconcileOrderLocked(Order leanOrder)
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
