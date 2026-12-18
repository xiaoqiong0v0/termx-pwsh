// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;

namespace Microsoft.PowerShell
{
    /// <summary>
    /// 后台写者的 OS 级事实：列出附着在当前 console 上的进程；绝不检查文本或 prompt 内容。
    /// </summary>
    internal static class ConsoleHostPtyWriters
    {
        /// <summary>除本 host 外没有其它进程附着。</summary>
        internal const string Clean = "clean";

        /// <summary>至少有一个除本 host 外的进程附着。</summary>
        internal const string Residual = "residual";

        /// <summary>无法探测 console；绝不视为 clean。</summary>
        internal const string Unknown = "unknown";

        /// <summary>
        /// console 进程列表上限；超出该上限一律视为 residual（本 host 也是条目之一）。
        /// </summary>
        private const int MaxConsoleProcesses = 256;

#if !UNIX
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern uint GetConsoleProcessList(uint[] processList, uint processCount);

        /// <summary>
        /// 探测是否有除本 host 外的进程附着在当前 console 上。
        /// </summary>
        /// <returns>clean、residual 或 unknown。</returns>
        internal static string Probe()
        {
            uint[] buffer = new uint[MaxConsoleProcesses];
            uint count;
            try
            {
                count = GetConsoleProcessList(buffer, (uint)buffer.Length);
            }
            catch
            {
                return Unknown;
            }

            if (count == 0)
            {
                // 无 console 或 API 失败：无法证明 PTY 干净。
                return Unknown;
            }

            uint self = (uint)Environment.ProcessId;
            uint scanned = Math.Min(count, (uint)buffer.Length);
            bool sawSelf = false;
            for (uint i = 0; i < scanned; i++)
            {
                if (buffer[i] == self)
                {
                    sawSelf = true;
                }
                else
                {
                    return Residual;
                }
            }

            if (count > buffer.Length)
            {
                // 附着进程数超过缓冲区容量：不视为 clean。
                return Residual;
            }

            return sawSelf ? Clean : Unknown;
        }
#else
        private const string ProcRoot = "/proc";
        private const string ProcSelfStatPath = "/proc/self/stat";

        /// <summary>
        /// 探测当前控制终端上除本 host 外的写者：仅 Linux 读取 /proc 的控制终端
        /// tty_nr 事实；非 Linux Unix 或任一探测失败返回 unknown（绝不视为 clean）。
        /// 限制：只按控制终端 tty_nr 匹配，setsid 或失去控制终端但仍保留 tty fd
        /// 的 daemon 可能逃逸；两次探测之间短暂出现的写者也不可见。
        /// </summary>
        /// <returns>clean、residual 或 unknown。</returns>
        internal static string Probe()
        {
            if (!OperatingSystem.IsLinux())
            {
                return Unknown;
            }

            try
            {
                if (!TryReadStat(ProcSelfStatPath, out _, out long selfTty) || selfTty <= 0)
                {
                    return Unknown;
                }

                string[] entries = Directory.GetDirectories(ProcRoot);
                bool sawSelf = false;
                int selfPid = Environment.ProcessId;
                foreach (string entry in entries)
                {
                    if (!int.TryParse(
                        Path.GetFileName(entry),
                        NumberStyles.None,
                        CultureInfo.InvariantCulture,
                        out int pid))
                    {
                        continue;
                    }

                    if (!TryReadStat(Path.Combine(entry, "stat"), out char state, out long ttyNr))
                    {
                        // 进程可能在枚举与读取之间退出：跳过，不当作异常。
                        continue;
                    }

                    if (state == 'Z' || state == 'X' || state == 'x')
                    {
                        // 僵尸/死进程不再写 console。
                        continue;
                    }

                    if (pid == selfPid)
                    {
                        sawSelf = true;
                    }
                    else if (ttyNr == selfTty)
                    {
                        return Residual;
                    }
                }

                return sawSelf ? Clean : Unknown;
            }
            catch
            {
                return Unknown;
            }
        }

        /// <summary>
        /// 从 /proc/&lt;pid&gt;/stat 解析状态字符与 tty_nr。comm 可含空格与右括号，
        /// 必须先定位最后一个 ')' 再对余下字段按空白分列。
        /// </summary>
        /// <param name="path">stat 文件路径。</param>
        /// <param name="state">进程状态字符。</param>
        /// <param name="ttyNr">控制终端 tty_nr；无控制终端时为 0。</param>
        /// <returns>读取并解析成功时为 true。</returns>
        private static bool TryReadStat(string path, out char state, out long ttyNr)
        {
            state = '\0';
            ttyNr = 0;

            try
            {
                string content = File.ReadAllText(path);
                int closeParen = content.LastIndexOf(')');
                if (closeParen < 0 || closeParen + 1 >= content.Length)
                {
                    return false;
                }

                // ')' 之后依次为 state、ppid、pgrp、session、tty_nr。
                string[] fields = content.Substring(closeParen + 1)
                    .Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
                if (fields.Length < 5 || fields[0].Length != 1)
                {
                    return false;
                }

                if (!long.TryParse(
                    fields[4],
                    NumberStyles.Integer,
                    CultureInfo.InvariantCulture,
                    out long parsedTty))
                {
                    return false;
                }

                state = fields[0][0];
                ttyNr = parsedTty;
                return true;
            }
            catch
            {
                return false;
            }
        }
#endif
    }
}
