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
using System.Threading.Tasks;
using System.Collections.Concurrent;

namespace QuantConnect.Brokerages.Alpaca.Tests.SigmaRail
{
    /// <summary>
    /// A proxy that lets nothing through: installed as the process's default proxy, it takes every HTTP and web socket
    /// request bound for a host off this machine, records the host, and refuses it. So no host off the machine, QuantConnect's
    /// included, is reachable, and the hosts a test tried are known.
    /// </summary>
    public sealed class TrapProxy : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly IWebProxy _previous;

        /// <summary>
        /// The hosts the requests were bound for, in the order they came
        /// </summary>
        public ConcurrentQueue<string> Hosts { get; } = new();

        public TrapProxy()
        {
            _listener.Start();
            _ = Task.Run(Serve);
            _previous = System.Net.Http.HttpClient.DefaultProxy;
            var address = new Uri($"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}");
            // loopback stays direct: the stand-ins for Alpaca and QuantConnect's API listen there
            System.Net.Http.HttpClient.DefaultProxy = new WebProxy(address) { BypassProxyOnLocal = true, BypassList = [@"^127\.0\.0\.1$", "^localhost$"] };
        }

        private async Task Serve()
        {
            while (!_stop.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(_stop.Token);
                }
                catch (Exception)
                {
                    return;
                }
                using (client)
                {
                    try
                    {
                        var stream = client.GetStream();
                        var line = await new StreamReader(stream, Encoding.ASCII).ReadLineAsync();
                        // "CONNECT host:443 HTTP/1.1" for https and wss, "GET http://host/... HTTP/1.1" for http
                        var target = line?.Split(' ')[1] ?? "";
                        Hosts.Enqueue(target.Contains("://") ? new Uri(target).Host : target.Split(':')[0]);
                        var refusal = Encoding.ASCII.GetBytes("HTTP/1.1 403 Forbidden\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                        await stream.WriteAsync(refusal);
                    }
                    catch (Exception)
                    {
                        // the client went away
                    }
                }
            }
        }

        public void Dispose()
        {
            System.Net.Http.HttpClient.DefaultProxy = _previous;
            _stop.Cancel();
            _listener.Stop();
        }
    }
}
