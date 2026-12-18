// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Management.Automation.Language;
using System.Management.Automation.Runspaces;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.PowerShell
{
    internal sealed partial class ConsoleHost
    {
        /// <summary>
        /// Out-of-band shell event channel. When the host did not inject the
        /// endpoint/token environment variables, every write is a no-op.
        /// </summary>
        private static readonly ConsoleHostShellEventChannel s_shellEvents =
            ConsoleHostShellEventChannel.CreateFromEnvironment();

        /// <summary>
        /// 当前线程正在执行的 host 交互 Prompt 嵌套深度。线程静态确保
        /// Prompt 作用域不会泄漏到其他线程；正常或异常退出都由
        /// <see cref="BeginInteractivePrompt"/> 返回的 using 作用域收尾。
        /// </summary>
        [ThreadStatic]
        private static int t_interactivePromptDepth;

        /// <summary>
        /// 进入 host 交互 Prompt 作用域：期间 WriteShellOutput 发出的 O 帧
        /// 携带 interactive=true。释放返回值即退出并恢复外层状态。
        /// </summary>
        internal static IDisposable BeginInteractivePrompt()
        {
            t_interactivePromptDepth++;
            return new InteractivePromptScope();
        }

        /// <summary>当前线程是否处于 host 交互 Prompt 作用域。</summary>
        private static bool IsInteractivePromptActive => t_interactivePromptDepth > 0;

        /// <summary>交互 Prompt 作用域退出句柄；重复 Dispose 幂等。</summary>
        private sealed class InteractivePromptScope : IDisposable
        {
            private bool _disposed;

            public void Dispose()
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                if (ConsoleHost.t_interactivePromptDepth > 0)
                {
                    ConsoleHost.t_interactivePromptDepth--;
                }
            }
        }

        /// <summary>
        /// Send a shell-integration event out of band. Never writes OSC to stdout:
        /// arbitrary child processes must not be able to forge command boundaries.
        /// </summary>
        private static void WriteShellEvent(
            string kind,
            int? code = null,
            string command = null,
            long? startedAtMs = null,
            long? endedAtMs = null,
            string ptyWriters = null)
        {
            s_shellEvents.Write(kind, code, command, startedAtMs, endedAtMs, ptyWriters);
        }

        /// <summary>
        /// Publish a chunk of command output out of band. Only the active
        /// command id receives output; prompts and input echo have no id.
        /// </summary>
        internal static void WriteShellOutput(string text, bool newLine)
        {
            if (string.IsNullOrEmpty(text))
            {
                return;
            }

            // 只有宿主交互 Prompt 作用域内的写入才带 interactive=true；
            // 提示文本本身仍作为命令可见输出，不做文本过滤或猜测。
            s_shellEvents.WriteOutput(
                newLine ? text + Environment.NewLine : text,
                IsInteractivePromptActive);
        }

        /// <summary>
        /// 把当前命令标为输出不确定：该命令无法隔离执行，D 帧会带
        /// dropped=true，transcript 随之标 incomplete。必须在 C 之后、D 之前
        /// 调用；没有活动命令时是 no-op，不会影响下一条命令。
        /// </summary>
        internal static void MarkOutputUncertain()
        {
            s_shellEvents.MarkCurrentCommandUncertain();
        }

        /// <summary>
        /// Command-boundary bookkeeping for the out-of-band event channel.
        /// Lives here (not in ConsoleHost.cs) so upstream merges only see two
        /// short call sites inside the input loop.
        /// </summary>
        private sealed partial class InputLoop
        {
            /// <summary>
            /// Emit the command-start boundary, or cancel the pending record for
            /// input that will not execute. Incomplete input is continued by the
            /// prompt loop, so it must not start a command.
            /// </summary>
            /// <param name="line">Input line about to be executed.</param>
            /// <returns>True when a command started and D should be emitted later.</returns>
            private static bool BeforeCommand(string line)
            {
                if (HasIncompleteParse(line))
                {
                    WriteShellEvent("X");
                    return false;
                }

                // C 之前先做带外同步：回显/prompt 已被 service 排空后才发 C，
                // C/D 窗口内才只剩命令输出。同步失败只降级，不阻塞命令执行。
                s_shellEvents.RequestSync(ConsoleHostShellEventChannel.SyncTimeoutMilliseconds);

                WriteShellEvent(
                    "C",
                    command: line,
                    startedAtMs: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    ptyWriters: ConsoleHostPtyWriters.Probe());
                return true;
            }

            /// <summary>
            /// Emit the command-end boundary with the resolved exit code. Skipped
            /// when no command started, or when execution still reports an
            /// incomplete parse (the command never ran).
            /// </summary>
            /// <param name="commandStarted">Result returned by <see cref="BeforeCommand"/>.</param>
            /// <param name="e">Execution exception, or null on success.</param>
            private void AfterCommand(bool commandStarted, Exception e)
            {
                if (!commandStarted || (e != null && IsIncompleteParseException(e)))
                {
                    return;
                }

                // The host's output writer can still hold buffered output when
                // execution returns. Flush content already produced so D is
                // queued after the command's visible output, not before it.
                try
                {
                    Console.Out.Flush();
                    Console.Error.Flush();
                }
                catch
                {
                    // Redirected/closed console streams: events still work.
                }

                // Ensure every O frame produced by this command is on the
                // event pipe before D. The write path owns the drain while
                // holding the command lock, so another thread cannot enqueue
                // O after D. This is event-queue drain, not a timing boundary.
                //
                // D 之前再做一次带外同步：service 屏障并把本命令已产生的
                // Output 真正应用后才回 K；失败由 D 的 dropped 标记降级。
                s_shellEvents.RequestSync(ConsoleHostShellEventChannel.SyncTimeoutMilliseconds);

                WriteShellEvent(
                    "D",
                    GetCommandExitCode(e),
                    endedAtMs: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    ptyWriters: ConsoleHostPtyWriters.Probe());
            }

            /// <summary>
            /// Resolve the exit code for the command that just completed.
            /// $? is authoritative: a successful command reports 0 even when a
            /// previous native command left a sticky LASTEXITCODE. Only a failed
            /// command falls back to LASTEXITCODE.
            /// </summary>
            /// <param name="exceptionThrown">Execution exception, or null on success.</param>
            /// <returns>Process-style exit code for the completed command.</returns>
            private int GetCommandExitCode(Exception exceptionThrown)
            {
                if (exceptionThrown is System.Management.Automation.ExitException exit)
                {
                    return exit.Argument switch
                    {
                        int code => code,
                        long code when code >= int.MinValue && code <= int.MaxValue => (int)code,
                        _ => 0,
                    };
                }

                // `exit N` calls SetShouldExit before the host loop returns; the
                // runspace is already closing, so $?/LASTEXITCODE are unavailable.
                if (_parent._setShouldExitCalled)
                {
                    return _parent._exitCodeFromRunspace;
                }

                if (exceptionThrown != null)
                {
                    return 1;
                }

                try
                {
                    Runspace currentRunspace = _parent.Runspace;
                    if (currentRunspace == null)
                    {
                        return 0;
                    }

                    object success = currentRunspace.SessionStateProxy.GetVariable("?");
                    if (!(success is bool succeeded) || succeeded)
                    {
                        return 0;
                    }

                    object lastExitCode = currentRunspace.SessionStateProxy.GetVariable("LASTEXITCODE");
                    if (lastExitCode is int intCode)
                    {
                        return intCode;
                    }

                    if (lastExitCode is long longCode
                        && longCode >= int.MinValue
                        && longCode <= int.MaxValue)
                    {
                        return (int)longCode;
                    }

                    return 1;
                }
                catch
                {
                    // The runspace may have been closed by 'exit'; fall back to success.
                }

                return 0;
            }

            /// <summary>
            /// Parse-only incomplete detection used before executing a command.
            /// </summary>
            /// <param name="line">Input line about to be executed.</param>
            /// <returns>True when the line parses as incomplete input.</returns>
            private static bool HasIncompleteParse(string line)
            {
                Parser.ParseInput(line, out _, out ParseError[] errors);
                foreach (ParseError error in errors)
                {
                    if (error.IncompleteInput)
                    {
                        return true;
                    }
                }

                return false;
            }
        }
    }

    /// <summary>
    /// Bounded, non-blocking event writer for the termx out-of-band channel.
    /// A dedicated background thread owns the connection; prompt handling only
    /// does a non-blocking TryAdd and never waits for I/O.
    /// </summary>
    internal sealed class ConsoleHostShellEventChannel
    {
        private const string EndpointVariable = "TERMX_EVENT_ENDPOINT";
        private const string TokenVariable = "TERMX_EVENT_TOKEN";
        private const string PipePrefix = "pipe:";
        private const string UnixPrefix = "unix:";
        private const int MaxQueuedEvents = 1024;
        private const int MaxOutputChunkChars = 512;
        private const int ConnectTimeoutMilliseconds = 3000;
        private const int OutputDrainTimeoutMilliseconds = 2000;

        /// <summary>
        /// 单次 sync 往返的上限（ms）。service 侧屏障预算更小，超时即降级。
        /// </summary>
        internal const int SyncTimeoutMilliseconds = 2000;
        private const int SyncReadTimeoutMilliseconds = 3000;

        private readonly BlockingCollection<string> _queue =
            new BlockingCollection<string>(new ConcurrentQueue<string>(), MaxQueuedEvents);

        private readonly string _endpoint;
        private readonly string _token;
        private readonly object _commandLock = new object();
        private readonly object _outputDrainLock = new object();
        private readonly ConcurrentDictionary<string, TaskCompletionSource<bool>> _pendingSyncs =
            new ConcurrentDictionary<string, TaskCompletionSource<bool>>();

        private int _pendingOutput;
        private bool _outputDropped;
        private bool _syncFailed;
        private bool _lastSyncOk = true;
        private volatile bool _enabled;
        private string _currentCommandId;

        private ConsoleHostShellEventChannel(string endpoint, string token)
        {
            _endpoint = endpoint;
            _token = token;
            _enabled = !string.IsNullOrEmpty(endpoint) && !string.IsNullOrEmpty(token);
            if (!_enabled)
            {
                return;
            }

            Thread worker = new Thread(Run)
            {
                IsBackground = true,
                Name = "termx-shell-events",
            };
            worker.Start();
        }

        /// <summary>
        /// Read and immediately clear the endpoint/token so child processes
        /// started after this point cannot inherit the token.
        /// </summary>
        internal static ConsoleHostShellEventChannel CreateFromEnvironment()
        {
            string endpoint = Environment.GetEnvironmentVariable(EndpointVariable);
            string token = Environment.GetEnvironmentVariable(TokenVariable);
            Environment.SetEnvironmentVariable(EndpointVariable, null);
            Environment.SetEnvironmentVariable(TokenVariable, null);
            return new ConsoleHostShellEventChannel(endpoint, token);
        }

        internal void Write(
            string kind,
            int? code = null,
            string command = null,
            long? startedAtMs = null,
            long? endedAtMs = null,
            string ptyWriters = null)
        {
            if (!_enabled)
            {
                return;
            }

            string line;
            switch (kind)
            {
                case "C":
                {
                    string commandId = Guid.NewGuid().ToString("N");
                    // Build, publish the active id and enqueue under the same
                    // lock as O/D: an O from another thread must never be
                    // queued before this command's C.
                    lock (_commandLock)
                    {
                        _currentCommandId = commandId;
                        _outputDropped = false;
                        // C 之前的 sync 失败不能被 C 的命令初始化清掉：D 仍需
                        // 把该命令标为 incomplete。
                        _syncFailed = !_lastSyncOk;
                        TryEnqueue(BuildLine(
                            kind,
                            code,
                            commandId,
                            command,
                            startedAtMs,
                            null,
                            ptyWriters: ptyWriters));
                    }
                    return;
                }
                case "D":
                {
                    lock (_commandLock)
                    {
                        string commandId = _currentCommandId;
                        _currentCommandId = null;

                        // Own the O drain here, while still holding the
                        // command lock: no other thread can enqueue O between
                        // the drain and D, so O can never follow D. The
                        // writer thread only needs _outputDrainLock, so this
                        // wait cannot deadlock. The timeout is a failure
                        // guard; D is still enqueued after it expires.
                        WaitForOutputDrain(OutputDrainTimeoutMilliseconds);

                        // dropped = 有 O 帧被丢弃，或 C 前/D 前任一 sync 失败；
                        // 现有字段即表达“该命令不完整”，不新增协议字段。
                        bool dropped = _outputDropped || _syncFailed || !_lastSyncOk;
                        _outputDropped = false;
                        _syncFailed = false;
                        TryEnqueue(BuildLine(
                            kind,
                            code,
                            commandId,
                            null,
                            null,
                            endedAtMs,
                            dropped,
                            ptyWriters));
                    }
                    return;
                }
                default:
                    line = BuildLine(
                        kind,
                        code,
                        null,
                        null,
                        null,
                        null,
                        ptyWriters: ptyWriters);
                    break;
            }

            TryEnqueue(line);
        }

        /// <summary>
        /// Non-blocking enqueue shared by C/D/O and other events. A full queue
        /// drops the frame instead of blocking the prompt; a closed channel is
        /// also treated as a drop. C/D call it while holding
        /// <see cref="_commandLock"/> so their order with O is fixed.
        /// </summary>
        /// <param name="line">Encoded JSON Lines frame.</param>
        /// <returns>True when the frame was queued.</returns>
        private bool TryEnqueue(string line)
        {
            try
            {
                return _queue.TryAdd(line);
            }
            catch (InvalidOperationException)
            {
                // Channel already closed; keep the prompt usable.
                return false;
            }
        }

        /// <summary>
        /// Publish command output as out-of-band `O` chunks. No output is
        /// published without an active command id, so prompt/input echo is
        /// excluded by construction.
        /// </summary>
        internal void WriteOutput(string text, bool interactive)
        {
            if (!_enabled || string.IsNullOrEmpty(text))
            {
                return;
            }

            // Hold the same command lock while checking id and enqueueing all
            // chunks. C publishes the id and enqueues under this lock; D
            // clears the id and enqueues under this lock, so O can never be
            // queued before C or after D. A full queue (capacity
            // MaxQueuedEvents) drops the chunk instead of blocking the prompt.
            lock (_commandLock)
            {
                string commandId = _currentCommandId;
                if (string.IsNullOrEmpty(commandId))
                {
                    return;
                }

                int offset = 0;
                while (offset < text.Length)
                {
                    int length = Math.Min(MaxOutputChunkChars, text.Length - offset);
                    // Do not split a UTF-16 surrogate pair across chunks.
                    if (length > 0
                        && offset + length < text.Length
                        && char.IsHighSurrogate(text[offset + length - 1]))
                    {
                        length--;
                    }
                    if (length <= 0)
                    {
                        break;
                    }

                    string chunk = text.Substring(offset, length);
                    string encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(chunk));
                    string line = "{\"v\":1,\"event\":\"O\",\"id\":"
                        + JsonSerializer.Serialize(commandId)
                        + ",\"data\":\""
                        + encoded
                        + "\""
                        + (interactive ? ",\"interactive\":true" : string.Empty)
                        + "}";
                    lock (_outputDrainLock)
                    {
                        _pendingOutput++;
                    }
                    if (!TryEnqueue(line))
                    {
                        // Queue full/closed: drop this and the remaining
                        // chunks, roll the drain counter back and let D pass.
                        // Remember the loss so the D event can flag
                        // incomplete transcript output.
                        lock (_outputDrainLock)
                        {
                            _pendingOutput--;
                            Monitor.PulseAll(_outputDrainLock);
                        }
                        _outputDropped = true;
                        return;
                    }
                    offset += length;
                }
            }
        }

        /// <summary>
        /// 在 command lock 内把当前命令标为输出不确定：D 会据此带上
        /// dropped=true，service 再把 transcript 标 incomplete。调用必须发生在
        /// C 之后、D 之前；没有活动命令时不设置任何标记，避免泄漏到下一条命令。
        /// </summary>
        internal void MarkCurrentCommandUncertain()
        {
            if (!_enabled)
            {
                return;
            }

            lock (_commandLock)
            {
                if (string.IsNullOrEmpty(_currentCommandId))
                {
                    return;
                }

                _syncFailed = true;
            }
        }

        /// <summary>
        /// Wait until all queued O frames have been written to the event pipe.
        /// D is queued only after this returns, so service observes O before D.
        /// Timeout is a failure guard, not a normal delay.
        /// </summary>
        internal bool WaitForOutputDrain(int timeoutMilliseconds)
        {
            long deadline = Environment.TickCount64 + timeoutMilliseconds;
            lock (_outputDrainLock)
            {
                while (_pendingOutput > 0)
                {
                    int remaining = (int)(deadline - Environment.TickCount64);
                    if (remaining <= 0)
                    {
                        return false;
                    }
                    Monitor.Wait(_outputDrainLock, remaining);
                }
                return true;
            }
        }

        /// <summary>
        /// Send a `S` sync request and wait for the matching `K` ack. The
        /// caller must not send C/D (or write a prompt) until this returns.
        /// Returns false on timeout/disconnect; the caller then degrades the
        /// command to incomplete instead of claiming precision.
        /// </summary>
        /// <param name="timeoutMilliseconds">Bounded wait for the ack.</param>
        /// <returns>True when service acknowledged success.</returns>
        internal bool RequestSync(int timeoutMilliseconds)
        {
            if (!_enabled)
            {
                // Non-injected hosts have no channel and no transcript to guard.
                _lastSyncOk = true;
                return true;
            }

            string id = Guid.NewGuid().ToString("N");
            TaskCompletionSource<bool> pending = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            _pendingSyncs[id] = pending;

            bool ok;
            if (!TryEnqueue(BuildLine("S", null, id, null, null, null)))
            {
                _pendingSyncs.TryRemove(id, out _);
                ok = false;
            }
            else
            {
                try
                {
                    ok = pending.Task.Wait(timeoutMilliseconds) && pending.Task.Result;
                }
                catch
                {
                    ok = false;
                }
                finally
                {
                    _pendingSyncs.TryRemove(id, out _);
                }
            }

            lock (_commandLock)
            {
                _lastSyncOk = ok;
            }
            return ok;
        }

        /// <summary>
        /// Parse one inbound JSON line; only `K` (sync ack) is meaningful here.
        /// Unknown or malformed frames are ignored, never treated as success.
        /// </summary>
        /// <param name="line">One JSON Lines frame from service.</param>
        private void HandleInboundLine(string line)
        {
            if (string.IsNullOrEmpty(line))
            {
                return;
            }

            try
            {
                using (JsonDocument document = JsonDocument.Parse(line))
                {
                    JsonElement root = document.RootElement;
                    if (!root.TryGetProperty("event", out JsonElement eventElement)
                        || eventElement.ValueKind != JsonValueKind.String
                        || !string.Equals(eventElement.GetString(), "K", StringComparison.Ordinal))
                    {
                        return;
                    }

                    if (!root.TryGetProperty("id", out JsonElement idElement)
                        || idElement.ValueKind != JsonValueKind.String)
                    {
                        return;
                    }

                    string id = idElement.GetString();
                    if (string.IsNullOrEmpty(id)
                        || !_pendingSyncs.TryRemove(id, out TaskCompletionSource<bool> pending))
                    {
                        return;
                    }

                    bool ok = root.TryGetProperty("code", out JsonElement codeElement)
                        && codeElement.ValueKind == JsonValueKind.Number
                        && codeElement.TryGetInt32(out int code)
                        && code == 0;
                    pending.TrySetResult(ok);
                }
            }
            catch (JsonException)
            {
                // Malformed frame: drop it; a real ack still completes the waiter.
            }
        }

        private void Run()
        {
            try
            {
                using (Stream stream = Connect(_endpoint))
                using (StreamReader reader = new StreamReader(stream, new UTF8Encoding(false)))
                using (StreamWriter writer = new StreamWriter(stream, new UTF8Encoding(false))
                {
                    AutoFlush = true,
                    NewLine = "\n",
                })
                {
                    // 同步读 ack，避免同一 pipe 上并发 Read/Write 互相阻塞。
                    // service 的 sync 上限短于该值；超时由 RequestSync 降级。
                    if (stream.CanTimeout)
                    {
                        stream.ReadTimeout = SyncReadTimeoutMilliseconds;
                    }

                    writer.WriteLine(BuildHello(_token));
                    foreach (string line in _queue.GetConsumingEnumerable())
                    {
                        writer.WriteLine(line);
                        if (line.Contains("\"event\":\"O\""))
                        {
                            lock (_outputDrainLock)
                            {
                                if (_pendingOutput > 0)
                                {
                                    _pendingOutput--;
                                }
                                Monitor.PulseAll(_outputDrainLock);
                            }
                        }
                        else if (line.Contains("\"event\":\"S\""))
                        {
                            string ack = reader.ReadLine();
                            if (ack != null)
                            {
                                HandleInboundLine(ack);
                            }
                        }
                    }
                }
            }
            catch
            {
                // Connect or write failed: permanently degrade to no-op.
                // Transcript falls back to best-effort; never fake an exit code.
            }
            finally
            {
                _enabled = false;
                // A dead event pipe must not make every later command wait the
                // full drain timeout: drop the pending O count and wake any
                // waiter so D is queued immediately.
                lock (_outputDrainLock)
                {
                    _pendingOutput = 0;
                    Monitor.PulseAll(_outputDrainLock);
                }
                // Wake sync waiters so they degrade instead of blocking.
                foreach (var entry in _pendingSyncs)
                {
                    entry.Value.TrySetResult(false);
                }
            }
        }

        private static string BuildHello(string token)
        {
            return $"{{\"v\":1,\"token\":\"{token}\"}}";
        }

        private static string BuildLine(
            string kind,
            int? code,
            string commandId,
            string command,
            long? startedAtMs,
            long? endedAtMs,
            bool dropped = false,
            string ptyWriters = null)
        {
            StringBuilder builder = new StringBuilder(128);
            builder.Append("{\"v\":1,\"event\":\"").Append(kind).Append('"');
            if (code.HasValue)
            {
                builder
                    .Append(",\"code\":")
                    .Append(code.Value.ToString(CultureInfo.InvariantCulture));
            }

            if (!string.IsNullOrEmpty(commandId))
            {
                builder.Append(",\"id\":").Append(JsonSerializer.Serialize(commandId));
            }

            // 命令文本可能包含引号、反斜杠或换行；必须由 JSON 序列化器转义。
            if (command != null)
            {
                builder.Append(",\"command\":").Append(JsonSerializer.Serialize(command));
            }

            if (startedAtMs.HasValue)
            {
                builder
                    .Append(",\"started_at_ms\":")
                    .Append(startedAtMs.Value.ToString(CultureInfo.InvariantCulture));
            }

            if (endedAtMs.HasValue)
            {
                builder
                    .Append(",\"ended_at_ms\":")
                    .Append(endedAtMs.Value.ToString(CultureInfo.InvariantCulture));
            }

            if (dropped)
            {
                builder.Append(",\"dropped\":true");
            }

            if (!string.IsNullOrEmpty(ptyWriters))
            {
                builder.Append(",\"pty_writers\":").Append(JsonSerializer.Serialize(ptyWriters));
            }

            builder.Append('}');
            return builder.ToString();
        }

        private static Stream Connect(string endpoint)
        {
            if (endpoint.StartsWith(PipePrefix, StringComparison.Ordinal))
            {
                string pipeName = endpoint.Substring(PipePrefix.Length);
                NamedPipeClientStream client = new NamedPipeClientStream(
                    ".",
                    pipeName,
                    PipeDirection.InOut,
                    PipeOptions.None);
                client.Connect(ConnectTimeoutMilliseconds);
                return client;
            }

            if (endpoint.StartsWith(UnixPrefix, StringComparison.Ordinal))
            {
#if UNIX
                string socketPath = endpoint.Substring(UnixPrefix.Length);
                Socket socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                socket.Connect(new UnixDomainSocketEndPoint(socketPath));
                return new NetworkStream(socket, ownsSocket: true);
#else
                throw new PlatformNotSupportedException("Unix event endpoint on Windows.");
#endif
            }

            throw new InvalidOperationException("Unknown shell event endpoint.");
        }
    }
}
