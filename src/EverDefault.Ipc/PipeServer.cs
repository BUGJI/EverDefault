using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Threading;

namespace EverDefault.Ipc
{
    /// <summary>
    /// Listens on a named pipe and dispatches each request to the supplied handler.
    /// One pool worker per connected client; clients are short-lived request/response calls.
    /// </summary>
    public sealed class PipeServer : IDisposable
    {
        private readonly object _sync = new object();
        private readonly string _pipeName;
        private readonly Func<IpcRequest, IpcResponse> _handler;
        private readonly ManualResetEvent _stop = new ManualResetEvent(false);
        private readonly List<NamedPipeServerStream> _clients = new List<NamedPipeServerStream>();

        private Thread _acceptThread;
        private NamedPipeServerStream _pending;
        private bool _disposed;

        public event Action<string> Log;

        public PipeServer(string pipeName, Func<IpcRequest, IpcResponse> handler)
        {
            _pipeName = pipeName;
            _handler = handler;
        }

        public void Start()
        {
            lock (_sync)
            {
                if (_disposed)
                    throw new ObjectDisposedException(nameof(PipeServer));

                if (_acceptThread != null)
                    return;

                _acceptThread = new Thread(AcceptLoop)
                {
                    IsBackground = true,
                    Name = "IpcAccept:" + _pipeName
                };
                _acceptThread.Start();
            }
        }

        private void AcceptLoop()
        {
            while (!_stop.WaitOne(0))
            {
                NamedPipeServerStream server = null;
                try
                {
                    server = PipeSecurityFactory.CreateServer(_pipeName);

                    lock (_sync)
                    {
                        if (_disposed)
                        {
                            server.Dispose();
                            return;
                        }

                        _pending = server;
                    }

                    server.WaitForConnection();

                    var client = server;
                    lock (_sync)
                    {
                        _pending = null;
                        if (_disposed)
                        {
                            client.Dispose();
                            return;
                        }

                        _clients.Add(client);
                    }

                    server = null;
                    ThreadPool.QueueUserWorkItem(
                        state => HandleClient((NamedPipeServerStream)state), client);
                }
                catch (Exception ex)
                {
                    if (_stop.WaitOne(0))
                        break;

                    Log?.Invoke("pipe accept: " + ex.Message);
                    if (_stop.WaitOne(250))
                        break;
                }
                finally
                {
                    server?.Dispose();
                }
            }
        }

        private void HandleClient(NamedPipeServerStream client)
        {
            try
            {
                using (client)
                {
                    while (client.IsConnected)
                    {
                        var json = PipeFraming.Read(client);
                        if (json == null)
                            break;

                        IpcResponse response;
                        try
                        {
                            var request = PipeFraming.Deserialize<IpcRequest>(json);
                            response = _handler(request) ?? IpcResponse.Fail("no handler response");
                        }
                        catch (Exception ex)
                        {
                            response = IpcResponse.Fail(ex.Message);
                        }

                        PipeFraming.Write(client, PipeFraming.Serialize(response));
                    }
                }
            }
            catch (EndOfStreamException)
            {
                // Normal client disconnect between frames.
            }
            catch (IOException)
            {
                // Broken pipe: the client went away mid-request.
            }
            catch (Exception ex)
            {
                Log?.Invoke("pipe client: " + ex.Message);
            }
            finally
            {
                lock (_sync)
                    _clients.Remove(client);
            }
        }

        public void Dispose()
        {
            Thread acceptThread;
            NamedPipeServerStream pending;
            List<NamedPipeServerStream> clients;

            lock (_sync)
            {
                if (_disposed)
                    return;

                _disposed = true;
                _stop.Set();

                acceptThread = _acceptThread;
                pending = _pending;
                _pending = null;
                clients = new List<NamedPipeServerStream>(_clients);
                _clients.Clear();
            }

            // Unblock WaitForConnection and any client blocked in a read.
            try
            {
                pending?.Dispose();
            }
            catch
            {
                // Best effort.
            }

            foreach (var client in clients)
            {
                try
                {
                    client.Dispose();
                }
                catch
                {
                    // Best effort.
                }
            }

            if (acceptThread != null && acceptThread != Thread.CurrentThread)
            {
                try
                {
                    acceptThread.Join(2000);
                }
                catch (ThreadStateException)
                {
                }
            }

            // Only dispose the event once the loop is known to have stopped; disposing it
            // under a still-running wait would throw on the background thread.
            if (acceptThread == null || !acceptThread.IsAlive)
                _stop.Dispose();
        }
    }
}
