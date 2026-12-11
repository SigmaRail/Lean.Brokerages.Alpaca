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
using System.Threading;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System.Collections.Generic;
using System.Collections.Concurrent;

namespace QuantConnect.Brokerages.Alpaca.Tests.SigmaRail
{
    /// <summary>
    /// A local stand-in for Alpaca's paper trading API: the account, positions, assets and orders over REST,
    /// and the trade update stream's authentication over a web socket. Orders it accepts are kept in
    /// <see cref="Orders"/>; <see cref="OpenOrders"/> is what it reports as open.
    /// </summary>
    public sealed class StubAlpaca : IDisposable
    {
        private readonly StubServer _server = new();

        /// <summary>
        /// The stub's address, for the brokerage's alpaca-api-url config key
        /// </summary>
        public string Address => _server.Address;

        /// <summary>
        /// Every request the stub received
        /// </summary>
        public IReadOnlyCollection<StubRequest> Requests => _server.Requests;

        /// <summary>
        /// Every order the stub accepted, as Alpaca order JSON, by its Alpaca id
        /// </summary>
        public ConcurrentDictionary<Guid, JObject> Orders { get; } = new();

        /// <summary>
        /// The orders the stub reports as open; by default the accepted orders that are still new or partly filled
        /// </summary>
        public Func<IEnumerable<JObject>> OpenOrders { get; set; }

        /// <summary>
        /// How long to wait before answering a request, from what it is; by default no wait
        /// </summary>
        public Func<StubRequest, TimeSpan> DelayBefore { get; set; } = _ => TimeSpan.Zero;

        /// <summary>
        /// How long to wait after a request has taken effect and before it is answered; by default no wait
        /// </summary>
        public Func<StubRequest, TimeSpan> DelayAfter { get; set; } = _ => TimeSpan.Zero;

        /// <summary>
        /// Whether to fail a request with a server error instead of answering it; by default none fails
        /// </summary>
        public Func<StubRequest, bool> Fail { get; set; } = _ => false;

        /// <summary>
        /// A refusal to answer a request with instead of answering it, its status and Alpaca's error body; by default none
        /// </summary>
        public Func<StubRequest, (int Status, string Body)?> Refuse { get; set; } = _ => null;

        /// <summary>
        /// Called with each REST request before it is answered
        /// </summary>
        public Action<StubRequest> Before { get; set; } = _ => { };

        /// <summary>
        /// Whether a request takes effect and then loses its answer, as when the connection drops on the way back
        /// </summary>
        public Func<StubRequest, bool> LoseAnswer { get; set; } = _ => false;

        /// <summary>
        /// Whether the trade update stream refuses to authorize, as with a lasting outage
        /// </summary>
        public bool RefuseStream { get; set; }

        public StubAlpaca()
        {
            OpenOrders = () => Orders.Values.Where(order => (string)order["status"] is "new" or "accepted" or "partially_filled");
            _server.Handler = Answer;
            _server.OnSocketMessage = AnswerSocket;
        }

        private (int, string) Answer(StubRequest request)
        {
            Before(request);
            Thread.Sleep(DelayBefore(request));
            if (Fail(request))
            {
                return (500, "{\"code\":50010000,\"message\":\"stub failure\"}");
            }
            if (Refuse(request) is { } refusal)
            {
                return refusal;
            }
            var answer = Route(request);
            Thread.Sleep(DelayAfter(request));
            return LoseAnswer(request) ? (0, null) : answer;
        }

        private (int, string) Route(StubRequest request)
        {
            switch (request.Method, request.Path)
            {
                case ("GET", "/v2/account"):
                    return (200, Account());
                case ("GET", "/v2/positions"):
                case ("GET", "/v2/assets"):
                    return (200, "[]");
                case ("GET", "/v2/orders"):
                    return (200, new JArray(OpenOrders()).ToString(Formatting.None));
                case ("POST", "/v2/orders"):
                    return (200, Accept(JObject.Parse(request.Body), replaces: null).ToString(Formatting.None));
            }
            if (request is { Method: "GET", Path: "/v2/orders:by_client_order_id" })
            {
                var clientOrderId = System.Web.HttpUtility.ParseQueryString(request.Query)["client_order_id"];
                var byClientOrderId = Orders.Values.FirstOrDefault(order => (string)order["client_order_id"] == clientOrderId);
                return byClientOrderId != null
                    ? (200, byClientOrderId.ToString(Formatting.None))
                    : (404, "{\"code\":40410000,\"message\":\"order not found\"}");
            }
            if (request.Method == "GET" && request.Path.StartsWith("/v2/orders/"))
            {
                return Orders.TryGetValue(Guid.Parse(request.Path["/v2/orders/".Length..]), out var known)
                    ? (200, known.ToString(Formatting.None))
                    : (404, "{\"code\":40410000,\"message\":\"order not found\"}");
            }
            if (request.Method == "PATCH" && request.Path.StartsWith("/v2/orders/"))
            {
                var replaced = Guid.Parse(request.Path["/v2/orders/".Length..]);
                if (!Orders.TryGetValue(replaced, out var original))
                {
                    return (404, "{\"code\":40410000,\"message\":\"order not found\"}");
                }
                var change = JObject.Parse(request.Body);
                var fields = (JObject)original.DeepClone();
                foreach (var property in change.Properties())
                {
                    fields[property.Name] = property.Value;
                }
                var replacing = Accept(fields, replaces: replaced);
                original["status"] = "replaced";
                original["replaced_by"] = replacing["id"];
                return (200, replacing.ToString(Formatting.None));
            }
            return (404, "{\"code\":40410000,\"message\":\"not found\"}");
        }

        private string AnswerSocket(string message)
        {
            var action = (string)JObject.Parse(message)["action"];
            return action switch
            {
                "auth" or "authenticate" when RefuseStream => "{\"stream\":\"authorization\",\"data\":{\"action\":\"authenticate\",\"status\":\"unauthorized\"}}",
                "auth" or "authenticate" => "{\"stream\":\"authorization\",\"data\":{\"action\":\"authenticate\",\"status\":\"authorized\"}}",
                "listen" => "{\"stream\":\"listening\",\"data\":{\"streams\":[\"trade_updates\"]}}",
                _ => null
            };
        }

        private JObject Accept(JObject request, Guid? replaces)
        {
            var order = Order(
                id: Guid.NewGuid(),
                clientOrderId: (string)request["client_order_id"] ?? Guid.NewGuid().ToString(),
                symbol: (string)request["symbol"],
                quantity: (string)request["qty"],
                side: (string)request["side"],
                type: (string)request["type"],
                timeInForce: (string)request["time_in_force"],
                limitPrice: (string)request["limit_price"],
                stopPrice: (string)request["stop_price"],
                replaces: replaces);
            Orders[(Guid)order["id"]] = order;
            return order;
        }

        /// <summary>
        /// An Alpaca order as the trading API returns it
        /// </summary>
        public static JObject Order(Guid id, string clientOrderId, string symbol, string quantity, string side, string type,
            string timeInForce = "day", string limitPrice = null, string stopPrice = null, string status = "new",
            string filledQuantity = "0", Guid? replaces = null)
        {
            const string now = "2026-12-10T15:00:00Z";
            return new JObject
            {
                ["id"] = id.ToString(),
                ["client_order_id"] = clientOrderId,
                ["created_at"] = now,
                ["updated_at"] = now,
                ["submitted_at"] = now,
                ["filled_at"] = null,
                ["expired_at"] = null,
                ["canceled_at"] = null,
                ["failed_at"] = null,
                ["replaced_at"] = null,
                ["replaced_by"] = null,
                ["replaces"] = replaces?.ToString(),
                ["asset_id"] = "b0b6dd9d-8b9b-48a9-ba46-b9d54906e415",
                ["symbol"] = symbol,
                ["asset_class"] = "us_equity",
                ["notional"] = null,
                ["qty"] = quantity,
                ["filled_qty"] = filledQuantity,
                ["filled_avg_price"] = null,
                ["order_class"] = "simple",
                ["order_type"] = type,
                ["type"] = type,
                ["side"] = side,
                ["time_in_force"] = timeInForce,
                ["limit_price"] = limitPrice,
                ["stop_price"] = stopPrice,
                ["status"] = status,
                ["extended_hours"] = false,
                ["legs"] = null,
                ["trail_percent"] = null,
                ["trail_price"] = null,
                ["hwm"] = null
            };
        }

        private static string Account()
        {
            return new JObject
            {
                ["id"] = "904837e3-3b76-47ec-b432-046db621571b",
                ["account_number"] = "PA0STUB000",
                ["status"] = "ACTIVE",
                ["crypto_status"] = "ACTIVE",
                ["currency"] = "USD",
                ["buying_power"] = "200000",
                ["regt_buying_power"] = "200000",
                ["daytrading_buying_power"] = "0",
                ["non_marginable_buying_power"] = "100000",
                ["options_buying_power"] = "100000",
                ["cash"] = "100000",
                ["accrued_fees"] = "0",
                ["pending_transfer_in"] = "0",
                ["portfolio_value"] = "100000",
                ["pattern_day_trader"] = false,
                ["trading_blocked"] = false,
                ["transfers_blocked"] = false,
                ["account_blocked"] = false,
                ["created_at"] = "2026-01-02T00:00:00Z",
                ["trade_suspended_by_user"] = false,
                ["multiplier"] = "2",
                ["shorting_enabled"] = true,
                ["equity"] = "100000",
                ["last_equity"] = "100000",
                ["long_market_value"] = "0",
                ["short_market_value"] = "0",
                ["initial_margin"] = "0",
                ["maintenance_margin"] = "0",
                ["last_maintenance_margin"] = "0",
                ["sma"] = "0",
                ["daytrade_count"] = 0,
                ["options_approved_level"] = 0,
                ["options_trading_level"] = 0
            }.ToString(Formatting.None);
        }

        /// <summary>
        /// Drops the trade update stream, as a lost connection would; the brokerage reconnects
        /// </summary>
        public void DropStream() => _server.DropSockets();

        /// <summary>
        /// Changes an accepted order the way Alpaca would, without sending its trade update
        /// </summary>
        public void Change(Guid id, string status, string filledQuantity = null, string averageFillPrice = null)
        {
            var order = Orders[id];
            order["status"] = status;
            if (filledQuantity != null)
            {
                order["filled_qty"] = filledQuantity;
                order["filled_avg_price"] = averageFillPrice;
            }
        }

        public void Dispose() => _server.Dispose();
    }
}
