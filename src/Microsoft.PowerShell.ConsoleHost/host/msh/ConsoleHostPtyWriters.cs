// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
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
        /// <summary>
        /// 非 Windows host 无法枚举 console 写者；绝不声称 clean。
        /// </summary>
        /// <returns>unknown。</returns>
        internal static string Probe()
        {
            return Unknown;
        }
#endif
    }
}
