using STTech.BytesIO.Core;
using STTech.BytesIO.Tcp.Entity;
using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Security.Authentication;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;

namespace STTech.BytesIO.Tcp
{
    /// <summary>
    /// TCP通信客户端
    /// </summary>
    public partial class TcpClient : BytesClient, ITcpClient
    {
        /// <summary>
        /// 内部TCP客户端
        /// </summary>
        protected Socket InnerClient { get; set; }

        /// <summary>
        /// 获取内部的TCP客户端
        /// </summary>
        /// <returns></returns>
        public Socket GetInnerClient() => InnerClient;

        /// <inheritdoc/>
        public override bool IsConnected
        {
            get
            {
                try
                {
                    return InnerClient != null && InnerClient.Connected;
                }
                catch (ObjectDisposedException)
                {
                    return false;
                }
            }
        }

        /// <inheritdoc/>
        public override int SendBufferSize { get; set; } = 32768;

        /// <summary>
        /// 内部状态
        /// </summary>
        private InnerStatus innerStatus = InnerStatus.Free;

        /// <summary>
        /// 状态锁
        /// </summary>
        private object lockerStatus = new object();

        /// <inheritdoc/>
        public override event EventHandler<DataReceivedEventArgs> OnDataReceived
        {
            add
            {
                base.OnDataReceived += value;

                if (IsConnected && ReceiveTaskCancellationTokenSource == null)
                {
                    StartReceiveDataTask();
                }
            }
            remove { base.OnDataReceived -= value; }
        }

        /// <summary>
        /// 构造TCP客户端
        /// </summary>
        public TcpClient()
        {
            InnerClient = CreateDefaultSocket();
        }

        private Socket CreateDefaultSocket()
        {
            var s = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            try { s.NoDelay = true; } catch { }
            return s;
        }

        /// <summary>
        /// 构造TCP客户端
        /// </summary>
        /// <param name="socket">内部的Socket对象（<c>System.Net.Sockets.Socket</c>）</param>
        public TcpClient(Socket socket)
        {
            this.InnerClient = socket;

            if (socket.Connected)
            {
                // 设置内部状态为忙碌
                innerStatus = InnerStatus.Busy;

                IPEndPoint point = (IPEndPoint)socket.RemoteEndPoint;
                Host = point.Address.ToString();
                Port = point.Port;

                GenerateNewConnectionId();
            }
        }

        /// <summary>
        /// 原生非阻塞异步建立连接（消除假异步 Sync-over-Async 与线程池饥饿隐患）
        /// </summary>
        public override async Task<ConnectResult> ConnectAsync(ConnectArgument argument = null)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            argument ??= new ConnectArgument();

            Socket socket;

            lock (lockerStatus)
            {
                // 如果client已经连接了，则此次连接无效
                if (InnerClient.Connected || innerStatus == InnerStatus.Busy)
                {
                    sw.Stop();
                    var failedArgs = new ConnectionFailedEventArgs(ConnectErrorCode.IsConnected) { CostTime = sw.Elapsed, State = argument.State };
                    RaiseConnectionFailed(this, failedArgs);
                    return new ConnectResult(ConnectErrorCode.IsConnected) { CostTime = sw.Elapsed };
                }

                // 设置内部状态为忙碌
                innerStatus = InnerStatus.Busy;
                socket = InnerClient;
            }

            try
            {
                // 建立连接
                socket.ReceiveBufferSize = ReceiveBufferSize;
                socket.SendBufferSize = SendBufferSize;

                if (localEndPoint != null)
                {
                    socket.Bind(localEndPoint);
                }

                using var cts = CancellationTokenSource.CreateLinkedTokenSource(argument.CancellationToken);
                if (argument.Timeout > 0 && argument.Timeout != Timeout.Infinite)
                {
                    cts.CancelAfter(argument.Timeout);
                }

                try
                {
#if NET5_0_OR_GREATER
                    await socket.ConnectAsync(Host, Port, cts.Token).ConfigureAwait(false);
#else
                    var connectTask = Task.Factory.FromAsync(
                        (cb, state) => socket.BeginConnect(Host, Port, cb, state),
                        socket.EndConnect,
                        null);

                    if (argument.Timeout > 0 && argument.Timeout != Timeout.Infinite)
                    {
                        var delayTask = Task.Delay(argument.Timeout, cts.Token);
                        var completed = await Task.WhenAny(connectTask, delayTask).ConfigureAwait(false);
                        if (completed != connectTask)
                        {
                            throw new TimeoutException($"连接服务器超时 ({argument.Timeout}ms)");
                        }
                    }
                    await connectTask.ConfigureAwait(false);
#endif
                }
                catch (OperationCanceledException) when (!argument.CancellationToken.IsCancellationRequested)
                {
                    ResetInnerClient();
                    innerStatus = InnerStatus.Free;
                    sw.Stop();
                    var failedArgs = new ConnectionFailedEventArgs(ConnectErrorCode.Timeout) { CostTime = sw.Elapsed, State = argument.State };
                    RaiseConnectionFailed(this, failedArgs);
                    return new ConnectResult(ConnectErrorCode.Timeout) { CostTime = sw.Elapsed };
                }
                catch (TimeoutException)
                {
                    ResetInnerClient();
                    innerStatus = InnerStatus.Free;
                    sw.Stop();
                    var failedArgs = new ConnectionFailedEventArgs(ConnectErrorCode.Timeout) { CostTime = sw.Elapsed, State = argument.State };
                    RaiseConnectionFailed(this, failedArgs);
                    return new ConnectResult(ConnectErrorCode.Timeout) { CostTime = sw.Elapsed };
                }

                // 是否使用SSL/TLS通信
                if (UseSsl)
                {
                    try
                    {
                        await InitializeSslStreamAsync().ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        ResetInnerClient();
                        innerStatus = InnerStatus.Free;
                        sw.Stop();
                        var failedArgs = new ConnectionFailedEventArgs(ConnectErrorCode.Error, ex) { CostTime = sw.Elapsed, State = argument.State };
                        RaiseConnectionFailed(this, failedArgs);
                        return new ConnectResult(ConnectErrorCode.Error, ex) { CostTime = sw.Elapsed };
                    }
                }

                // 生成新连接上下文标识
                GenerateNewConnectionId();

                sw.Stop();
                // 执行连接成功回调事件
                RaiseConnectedSuccessfully(this, new ConnectedSuccessfullyEventArgs() { CostTime = sw.Elapsed, State = argument.State });

                // 启动接收数据的异步任务
                StartReceiveDataTask();

                // 设置内部状态为空闲
                innerStatus = InnerStatus.Free;

                return new ConnectResult() { CostTime = sw.Elapsed };
            }
            catch (Exception ex)
            {
                sw.Stop();
                // 重置TCP客户端
                ResetInnerClient();

                // 设置内部状态为空闲
                innerStatus = InnerStatus.Free;

                // 返回操作错误结果
                if (ex is SocketException socketEx)
                {
                    switch (socketEx.SocketErrorCode)
                    {
                        case SocketError.InvalidArgument:
                        case SocketError.AddressAlreadyInUse:
                        case SocketError.AddressFamilyNotSupported:
                        case SocketError.AddressNotAvailable:
                        case SocketError.DestinationAddressRequired:
                        case SocketError.HostNotFound:
                        case SocketError.ProtocolFamilyNotSupported:
                        case SocketError.ProtocolNotSupported:
                        case SocketError.ProtocolOption:
                        case SocketError.ProtocolType:
                            var failedArgsParam = new ConnectionFailedEventArgs(ConnectErrorCode.ConnectionParameterError, ex) { CostTime = sw.Elapsed, State = argument.State };
                            RaiseConnectionFailed(this, failedArgsParam);
                            return new ConnectResult(ConnectErrorCode.ConnectionParameterError, ex) { CostTime = sw.Elapsed };
                        default:
                            var failedArgsLocal = new ConnectionFailedEventArgs(ConnectErrorCode.Error, ex) { CostTime = sw.Elapsed, State = argument.State };
                            RaiseConnectionFailed(this, failedArgsLocal);
                            return new ConnectResult(ConnectErrorCode.Error, ex) { CostTime = sw.Elapsed };
                    }
                }
                else
                {
                    var failedArgs = new ConnectionFailedEventArgs(ConnectErrorCode.Error, ex) { CostTime = sw.Elapsed, State = argument.State };
                    RaiseConnectionFailed(this, failedArgs);
                    return new ConnectResult(ConnectErrorCode.Error, ex) { CostTime = sw.Elapsed };
                }
            }
        }

        /// <summary>
        /// 同步建立连接（基于异步管道封装）
        /// </summary>
        public override ConnectResult Connect(ConnectArgument argument = null)
        {
            return ConnectAsync(argument).GetAwaiter().GetResult();
        }

        /// <summary>
        /// 异步初始化客户端SSL通信流
        /// </summary>
        public async Task InitializeSslStreamAsync()
        {
            if (SslStream != null)
            {
                try { SslStream.Close(); } catch { }
                try { SslStream.Dispose(); } catch { }
                SslStream = null;
            }

            // 创建SSL流
            var netStream = new NetworkStream(InnerClient, ownsSocket: false);
#if NET7_0_OR_GREATER
            SslStream = new SslStream(netStream, false, RemoteCertificateValidationHandle ?? RemoteCertificateValidateCallback, LocalCertificateSelectionHandle ?? LocalCertificateSelectionCallback);
#else
            SslStream = new SslStream(netStream, false, RemoteCertificateValidationHandle ?? RemoteCertificateValidateCallback, LocalCertificateSelectionHandle ?? LocalCertificateSelectionCallback, EncryptionPolicy.AllowNoEncryption);
#endif
            var clientCertificates = Certificate != null ? new X509CertificateCollection(new[] { Certificate }) : new X509CertificateCollection();
            await SslStream.AuthenticateAsClientAsync(ServerCertificateName, clientCertificates, SslProtocol, false).ConfigureAwait(false);

            // 执行TLS通信验证通过的回调事件
            PerformTlsVerifySuccessfully(this, new TlsVerifySuccessfullyEventArgs(SslStream));
        }

        /// <summary>
        /// 初始化SSL通信流
        /// </summary>
        public void InitializeSslStream()
        {
            InitializeSslStreamAsync().GetAwaiter().GetResult();
        }

        /// <summary>
        /// 作为服务端异步初始化SSL通信流
        /// </summary>
        /// <param name="serverCertificate">服务端证书</param>
        /// <param name="sslProtocol">SSL/TLS协议版本</param>
        public async Task InitializeSslStreamAsServerAsync(X509Certificate serverCertificate, SslProtocols sslProtocol = SslProtocols.Tls12)
        {
            if (SslStream != null)
            {
                try { SslStream.Close(); } catch { }
                try { SslStream.Dispose(); } catch { }
                SslStream = null;
            }

            var netStream = new NetworkStream(InnerClient, ownsSocket: false);
#if NET7_0_OR_GREATER
            SslStream = new SslStream(netStream, false, RemoteCertificateValidationHandle ?? RemoteCertificateValidateCallback, LocalCertificateSelectionHandle ?? LocalCertificateSelectionCallback);
#else
            SslStream = new SslStream(netStream, false, RemoteCertificateValidationHandle ?? RemoteCertificateValidateCallback, LocalCertificateSelectionHandle ?? LocalCertificateSelectionCallback, EncryptionPolicy.AllowNoEncryption);
#endif
            await SslStream.AuthenticateAsServerAsync(serverCertificate, false, sslProtocol, false).ConfigureAwait(false);

            // 执行TLS通信验证通过的回调事件
            PerformTlsVerifySuccessfully(this, new TlsVerifySuccessfullyEventArgs(SslStream));
        }

        /// <summary>
        /// 作为服务端初始化SSL通信流
        /// </summary>
        /// <param name="serverCertificate">服务端证书</param>
        /// <param name="sslProtocol">SSL/TLS协议版本</param>
        public void InitializeSslStreamAsServer(X509Certificate serverCertificate, SslProtocols sslProtocol = SslProtocols.Tls12)
        {
            InitializeSslStreamAsServerAsync(serverCertificate, sslProtocol).GetAwaiter().GetResult();
        }

        /// <summary>
        /// 重置内部客户端
        /// </summary>
        private void ResetInnerClient()
        {
            SslStream?.Dispose();
            SslStream = null;
            InnerClient?.Dispose();
            InnerClient = CreateDefaultSocket();
        }

        /// <inheritdoc/>
        public override DisconnectResult Disconnect(DisconnectArgument argument = null)
        {
            argument ??= new DisconnectArgument();

            // 若用户指定优雅排空，则卡在这里至多 3 秒等待异步发送队列消费完毕再暴力拆毁 Socket。
            if (argument.GracefulShutdown) WaitAndDrainSendQueue(3000);

            lock (lockerStatus)
            {
                // 如果TcpClient没有关闭，则关闭连接
                if (InnerClient != null && (IsConnected || innerStatus == InnerStatus.Busy))
                {
                    // 立即将内部状态标记为空闲，避免断开过程中的异常回调引发无限递归重入
                    innerStatus = InnerStatus.Free;

                    try
                    {
                        // 停止收发（安全关闭，忽略对端已断开导致的异常）
                        try
                        {
                            if (InnerClient.Connected)
                            {
                                InnerClient.Shutdown(SocketShutdown.Both);
                            }
                        }
                        catch (Exception)
                        {
                            // 忽略 Shutdown 异常
                        }

                        // 关闭异步任务
                        CancelReceiveDataTask();

                        // 关闭内部Socket客户端
                        try
                        {
                            InnerClient.Close();
                        }
                        catch (Exception) { }
                    }
                    catch (Exception ex)
                    {
                        RaiseExceptionOccurs(this, new ExceptionOccursEventArgs(ex));
                    }
                    finally
                    {
                        // 重置TCP客户端
                        ResetInnerClient();
                    }

                    // 执行通信已断开的回调事件 
                    RaiseDisconnected(this, new DisconnectedEventArgs(argument.ReasonCode, argument.Exception));

                    return new DisconnectResult();
                }
                else
                {
                    // 当前无连接
                    return new DisconnectResult(DisconnectErrorCode.NoConnection);
                }
            }
        }

        /// <inheritdoc/>
        protected override async Task SendHandlerAsync(SendArgs sendArgs)
        {
            try
            {
                if (!IsConnected)
                {
                    throw new InvalidOperationException("TCP客户端未连接，无法发送数据。");
                }

                if (UseSsl)
                {
                    await SslStream.WriteAsync(sendArgs.Data, 0, sendArgs.Data.Length).ConfigureAwait(false);
                    if (sendArgs.Options.FlushImmediately)
                    {
                        await SslStream.FlushAsync().ConfigureAwait(false);
                    }
                }
                else
                {
                    // 发送数据
                    await Task.Factory.FromAsync(
                        (cb, state) => InnerClient.BeginSend(sendArgs.Data, 0, sendArgs.Data.Length, SocketFlags.None, cb, state),
                        InnerClient.EndSend,
                        null).ConfigureAwait(false);
                }
                // 执行数据已发送的回调事件
                RaiseDataSent(this, new DataSentEventArgs(sendArgs.Data));

                // 异步延时
                if (sendArgs.Options.PauseTime > 0)
                {
                    await Task.Delay(sendArgs.Options.PauseTime).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                // 通信异常
                RaiseExceptionOccurs(this, new ExceptionOccursEventArgs(ex));
                throw;
            }
        }

        /// <inheritdoc/>
        protected override async Task ReceiveDataHandleAsync(CancellationToken cancellationToken)
        {
            Socket socket = InnerClient;
            Stream stream = null;
            try
            {
                stream = UseSsl ? SslStream : new NetworkStream(socket);
                while (IsConnected && !cancellationToken.IsCancellationRequested)
                {
                    // 从 ArrayPool 租借缓冲区
                    byte[] buffer = RentBuffer();
                    try
                    {
                        if (stream == null)
                        {
                            break;
                        }

                        // 异步无阻塞读取数据
                        int len = await stream.ReadAsync(buffer, 0, ReceiveBufferSize, cancellationToken).ConfigureAwait(false);

                        if (len == 0)
                        {
                            // 未读到数据，TCP底层正常断开(返回0代表FIN到达)，直接被动断开回收资源
                            ArrayPool<byte>.Shared.Return(buffer);
                            Disconnect(new DisconnectArgument(DisconnectionReasonCode.Passive));
                            return;
                        }

                        // 创建 ReceiveContext（零拷贝，直接引用池化数组的有效slice）
                        var context = CreateReceiveContext(buffer, 0, len);
                        InvokeDataReceivedEventCallback(context);
                    }
                    catch (Exception ex)
                    {
                        ArrayPool<byte>.Shared.Return(buffer);
                        Disconnect(new DisconnectArgument(DisconnectionReasonCode.Passive, ex));
                        return;
                    }
                }
            }
            catch (Exception ex)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    return;
                }

                // 如果已经断开连接且非主动取消，检查是否是底层的 Socket 被释放导致的
                bool isSocketConnected = false;
                try { isSocketConnected = socket.Connected; } catch (ObjectDisposedException) { }

                if (!isSocketConnected)
                {
                    if (ex is IOException && ex.InnerException != null)
                    {
                        if (ex.InnerException is SocketException ex2)
                        {
                            switch (ex2.SocketErrorCode)
                            {
                                case SocketError.ConnectionReset:       // 此连接由远程对等计算机重置
                                    {
                                        innerStatus = InnerStatus.Busy;
                                        Disconnect(new DisconnectArgument(DisconnectionReasonCode.Passive));
                                        return;
                                    }
                                case SocketError.ConnectionAborted:     // 此连接由 .NET 或基础套接字提供程序中止
                                case SocketError.Interrupted:           // 已取消阻止 Socket 调用的操作
                                    {
                                        return;
                                    }
                            }
                        }
                    }
                }

                // 回调异常事件
                RaiseExceptionOccurs(this, new ExceptionOccursEventArgs(ex));

                // 抛出异常信息将传递给框架的任务出错处理机制
                throw;
            }
            finally
            {
                stream?.Dispose();
            }
        }

        /// <inheritdoc/>
        protected override void ReceiveDataCompletedHandle()
        {
            SslStream = null;
            // 重置TCP客户端
            ResetInnerClient();
        }

        /// <inheritdoc/>
        public override void Dispose()
        {
            base.Dispose();
            InnerClient?.Dispose();
            InnerClient = null;
        }

        /// <summary>
        /// 内部客户端的连接状态
        /// </summary>
        private enum InnerStatus
        {
            Free,
            Busy,
        }
    }

    public partial class TcpClient : ITcpClient
    {
        /// <inheritdoc/>
        public string Host { get; set; } = "127.0.0.1";

        /// <inheritdoc/>
        public int Port { get; set; } = 8086;

        /// <inheritdoc/>
        public IPEndPoint LocalEndPoint
        {
            get
            {
                return IsConnected ? ((IPEndPoint)InnerClient.LocalEndPoint) : localEndPoint;
            }
            set => localEndPoint = value;
        }
        private IPEndPoint localEndPoint;

        /// <inheritdoc/>
        public IPEndPoint RemoteEndPoint
        {
            get
            {
                try
                {
                    return IsConnected ? (IPEndPoint)InnerClient?.RemoteEndPoint : null;
                }
                catch
                {
                    return null;
                }
            }
        }

        /// <inheritdoc/>
        [Obsolete("该属性已过时。请通过 LocalEndPoint 属性获取本地端口号。")]
        public int LocalPort => LocalEndPoint?.Port ?? 0;
    }
}
