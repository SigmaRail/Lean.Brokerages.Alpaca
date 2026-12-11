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
using System.IO;
using System.Net;
using System.Text;
using System.Threading;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Threading.Tasks;
using System.Collections.Concurrent;

namespace QuantConnect.Brokerages.Alpaca.Tests.SigmaRail
{
    /// <summary>
    /// One request a <see cref="StubServer"/> received
    /// </summary>
    public record StubRequest(string Method, string Path, string Query, string Body, bool IsWebSocket);

    /// <summary>
    /// A local HTTP and web socket server on a free loopback port that records every request it receives.
    /// REST requests are answered by <see cref="Handler"/> (status 0 closes the connection with no answer), each text message on a web socket by <see cref="OnSocketMessage"/>.
    /// </summary>
    public sealed class StubServer : IDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly CancellationTokenSource _stop = new();
        private readonly ConcurrentDictionary<WebSocket, bool> _sockets = new();

        /// <summary>
        /// The server's address, for example http://127.0.0.1:5123/
        /// </summary>
        public string Address { get; }

        /// <summary>
        /// Every request received, in order
        /// </summary>
        public ConcurrentQueue<StubRequest> Requests { get; } = new();

        /// <summary>
        /// Answers a REST request with a status code and a JSON body; unset, every request gets a 404
        /// </summary>
        public Func<StubRequest, (int Status, string Body)> Handler { get; set; }

        /// <summary>
        /// Answers a text message received on a web socket; null sends nothing back
        /// </summary>
        public Func<string, string> OnSocketMessage { get; set; }

        public StubServer()
        {
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            var port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();

            Address = $"http://127.0.0.1:{port}/";
            _listener.Prefixes.Add(Address);
            _listener.Start();
            Task.Run(AcceptLoop);
        }

        private async Task AcceptLoop()
        {
            while (!_stop.IsCancellationRequested)
            {
                HttpListenerContext context;
                try
                {
                    context = await _listener.GetContextAsync();
                }
                catch (Exception)
                {
                    return;
                }
                _ = Task.Run(() => Serve(context));
            }
        }

        private async Task Serve(HttpListenerContext context)
        {
            var request = context.Request;
            string body;
            using (var reader = new StreamReader(request.InputStream, Encoding.UTF8))
            {
                body = await reader.ReadToEndAsync();
            }
            var received = new StubRequest(request.HttpMethod, request.Url.AbsolutePath, request.Url.Query, body, request.IsWebSocketRequest);
            Requests.Enqueue(received);

            if (request.IsWebSocketRequest)
            {
                var socket = (await context.AcceptWebSocketAsync(null)).WebSocket;
                _sockets[socket] = true;
                try
                {
                    await ServeSocket(socket);
                }
                finally
                {
                    _sockets.TryRemove(socket, out _);
                }
                return;
            }

            var (status, text) = Handler?.Invoke(received) ?? (404, "{\"message\":\"not found\"}");
            if (status == 0)
            {
                // the answer is lost: the connection closes with none
                context.Response.Abort();
                return;
            }
            var bytes = Encoding.UTF8.GetBytes(text);
            context.Response.StatusCode = status;
            context.Response.ContentType = "application/json";
            context.Response.ContentLength64 = bytes.Length;
            await context.Response.OutputStream.WriteAsync(bytes);
            context.Response.Close();
        }

        private async Task ServeSocket(WebSocket socket)
        {
            var buffer = new byte[64 * 1024];
            while (socket.State == WebSocketState.Open && !_stop.IsCancellationRequested)
            {
                using var message = new MemoryStream();
                WebSocketReceiveResult result;
                try
                {
                    do
                    {
                        result = await socket.ReceiveAsync(buffer, _stop.Token);
                        message.Write(buffer, 0, result.Count);
                    }
                    while (!result.EndOfMessage);
                }
                catch (Exception)
                {
                    return;
                }
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    return;
                }

                var reply = OnSocketMessage?.Invoke(Encoding.UTF8.GetString(message.ToArray()));
                if (reply != null)
                {
                    await socket.SendAsync(Encoding.UTF8.GetBytes(reply), WebSocketMessageType.Text, true, _stop.Token);
                }
            }
        }

        /// <summary>
        /// Closes every open web socket from the server's side, as a dropped connection would
        /// </summary>
        public void DropSockets()
        {
            foreach (var socket in _sockets.Keys)
            {
                try
                {
                    socket.CloseOutputAsync(WebSocketCloseStatus.EndpointUnavailable, "dropped", CancellationToken.None).Wait(TimeSpan.FromSeconds(5));
                }
                catch (Exception)
                {
                    // already closed
                }
            }
        }

        public void Dispose()
        {
            _stop.Cancel();
            _listener.Close();
        }
    }
}
