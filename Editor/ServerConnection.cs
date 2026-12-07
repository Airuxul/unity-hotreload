using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using UnityEngine;

namespace Air.HotReload.Editor
{
    /// <summary>
    /// 到服务进程的一条本机 TCP 连接，收发 JSON 行。域重载前关掉，重载后新建一条连回同一个进程。
    /// 读线程把消息放进队列，主线程取。
    /// </summary>
    sealed class ServerConnection : IDisposable
    {
        /// <summary>只在 Unity 侧出现的消息类型：连接断了（服务崩了或口令不对）。</summary>
        public const string Disconnected = "disconnected";

        public readonly ConcurrentQueue<AirHRMessage> Messages = new ConcurrentQueue<AirHRMessage>();
        TcpClient _tcp;
        StreamWriter _writer;
        volatile bool _closed;

        public bool IsConnected => _tcp != null && !_closed;

        /// <summary>连到 127.0.0.1:port 并发出口令与协议版本。连不上返回 false。</summary>
        public bool Connect(int port, string token)
        {
            try
            {
                _tcp = new TcpClient { NoDelay = true };
                var pending = _tcp.BeginConnect(IPAddress.Loopback, port, null, null);
                if (!pending.AsyncWaitHandle.WaitOne(500))
                {
                    Dispose();
                    return false;
                }
                _tcp.EndConnect(pending);
                var stream = _tcp.GetStream();
                _writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
                var reader = new StreamReader(stream, new UTF8Encoding(false));
                var tcp = _tcp;
                new Thread(() => ReadLoop(tcp, reader)) { IsBackground = true, Name = "AirHotReload.Reader" }.Start();
                return Send(new AirHRCommand { cmd = AirHRCommands.Hello, token = token, protocol = AirHRProtocol.Version });
            }
            catch (Exception e) when (e is SocketException || e is IOException || e is ObjectDisposedException)
            {
                Dispose();
                return false;
            }
        }

        void ReadLoop(TcpClient tcp, StreamReader reader)
        {
            try
            {
                string line;
                while ((line = reader.ReadLine()) != null) OnLine(line);
            }
            catch (Exception e) when (e is IOException || e is ObjectDisposedException || e is SocketException)
            {
            }
            if (!_closed) Messages.Enqueue(new AirHRMessage { type = Disconnected });
            try { tcp.Close(); }
            catch (Exception e) when (e is SocketException || e is ObjectDisposedException) { }
        }

        void OnLine(string line)
        {
            if (string.IsNullOrEmpty(line)) return;
            try
            {
                Messages.Enqueue(JsonUtility.FromJson<AirHRMessage>(line));
            }
            catch (Exception)
            {
                Messages.Enqueue(new AirHRMessage { type = AirHRMessages.Log, message = line });
            }
        }

        public bool Send(AirHRCommand cmd)
        {
            if (!IsConnected || _writer == null) return false;
            try
            {
                _writer.WriteLine(JsonUtility.ToJson(cmd));
                return true;
            }
            catch (Exception e) when (e is IOException || e is ObjectDisposedException || e is SocketException)
            {
                return false;
            }
        }

        /// <summary>
        /// 发完这条命令就放手：只半关发送方向，读线程读到对端关闭后再关 socket，期间不再报断线。
        /// 直接 Close 时接收缓冲里若有没读的数据（服务端连上就推积压日志），系统发 RST，对端可能读不到这条命令。
        /// </summary>
        public void SendAndRelease(AirHRCommand cmd)
        {
            Send(cmd);
            _closed = true;
            try { _tcp?.Client.Shutdown(SocketShutdown.Send); }
            catch (Exception e) when (e is SocketException || e is ObjectDisposedException) { }
            _tcp = null;
            _writer = null;
        }

        /// <summary>只断开连接，服务进程不受影响。</summary>
        public void Dispose()
        {
            _closed = true;
            try { _tcp?.Close(); }
            catch (Exception e) when (e is SocketException || e is ObjectDisposedException) { }
            _tcp = null;
            _writer = null;
        }
    }
}
