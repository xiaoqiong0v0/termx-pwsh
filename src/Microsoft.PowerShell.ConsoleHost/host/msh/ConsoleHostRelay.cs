// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Management.Automation;
using System.Management.Automation.Language;
using System.Management.Automation.Runspaces;
using System.Text;

namespace Microsoft.PowerShell
{
    /// <summary>
    /// Command-line rewriting for the termx relay. Only a bare interactive
    /// child-shell command is rewritten; arguments, scripts, paths,
    /// aliases/functions and redirected stdin fall through unchanged.
    /// </summary>
    internal static class ConsoleHostRelay
    {
        private const string ConfigDirVariable = "TERMX_CONFIG_DIR";
        private const string SessionIdVariable = "TERMX_SESSION_ID";
        private const string RelayPathVariable = "TERMX_RELAY_PATH";
        private const string RuntimeIdVariable = "TERMX_RUNTIME_ID";

        /// <summary>
        /// 控制台隔离矩阵的目标 cmdlet：Windows 仅 <c>-NoNewWindow</c> 继承父
        /// console，Unix 对真实应用默认继承 stdio（无需 <c>-NoNewWindow</c>）。
        /// </summary>
        private const string StartProcessCmdletName = "Start-Process";

        /// <summary>
        /// Maximum hops followed while walking an alias chain to its target.
        /// </summary>
        private const int MaxAliasDepth = 8;

        /// <summary>
        /// Shells whose bare invocation starts an interactive child session.
        /// </summary>
        private static bool s_missingRelayWarned;

        private static readonly HashSet<string> s_managedShells = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "pwsh",
            "pwsh.exe",
            "powershell",
            "powershell.exe",
            "bash",
            "bash.exe",
            "sh",
            "zsh",
            "fish",
        };

        /// <summary>
        /// Built-in aliases of <see cref="StartProcessCmdletName"/>. The
        /// rewrite re-runs the original line in a fresh <c>-NoProfile</c>
        /// host, so only names that exist in a default session may be taken
        /// over; a session-defined alias or function is not on this list.
        /// </summary>
        private static readonly HashSet<string> s_startProcessAliases = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "start",
            "saps",
        };

        /// <summary>
        /// Guard so a repeated <c>-NoNewWindow -PassThru</c> warns only once.
        /// </summary>
        private static bool s_passThruWarned;

        /// <summary>
        /// Guard so a repeated inheritance form without <c>-Wait</c> warns only once.
        /// </summary>
        private static bool s_noWaitWarned;

        /// <summary>
        /// Guard so a repeated Start-Process invocation that cannot be isolated
        /// statically (multi-statement, splatting, dynamic switch) warns once.
        /// </summary>
        private static bool s_staticIsolationWarned;

        /// <summary>
        /// Guard so a repeated Start-Process -Confirm that may inherit the
        /// parent console warns only once (separate warning layer).
        /// </summary>
        private static bool s_confirmWarned;

        /// <summary>
        /// Guard so a repeated eligible Start-Process without relay configuration
        /// warns only once; independent from the bare child-shell relay guard.
        /// </summary>
        private static bool s_startProcessMissingRelayWarned;

        /// <summary>
        /// Start-Process 中会影响控制台隔离判定的参数；含公共参数，
        /// 用于按 PowerShell 绑定规则解析别名与无歧义前缀。
        /// </summary>
        private enum StartProcessParameter
        {
            FilePath,
            ArgumentList,
            Credential,
            WorkingDirectory,
            LoadUserProfile,
            NoNewWindow,
            PassThru,
            RedirectStandardError,
            RedirectStandardInput,
            RedirectStandardOutput,
            Verb,
            WindowStyle,
            Wait,
            UseNewEnvironment,
            Environment,
            Verbose,
            Debug,
            ErrorAction,
            WarningAction,
            InformationAction,
            ProgressAction,
            ErrorVariable,
            WarningVariable,
            InformationVariable,
            OutVariable,
            OutBuffer,
            PipelineVariable,
            WhatIf,
            Confirm,
        }

        /// <summary>
        /// 单个 Start-Process 参数的规范名、官方别名与开关属性。
        /// </summary>
        private sealed class StartProcessParameterSpec
        {
            internal StartProcessParameterSpec(
                StartProcessParameter parameter,
                bool isSwitch,
                params string[] names)
            {
                Parameter = parameter;
                IsSwitch = isSwitch;
                Names = names;
            }

            internal StartProcessParameter Parameter { get; }

            internal bool IsSwitch { get; }

            internal string[] Names { get; }
        }

        /// <summary>
        /// 与 Process.cs 的 Parameter/Alias 声明以及 Public 公共参数表同步：
        /// CommonParameters.cs 的 vb/db/ea/wa/infa/proga/ev/wv/iv/ov/ob/pv，
        /// UserFeedbackParameters.cs 的 wi/cf。前缀解析按全部规范名与别名判定。
        /// </summary>
        private static readonly StartProcessParameterSpec[] s_startProcessParameterSpecs =
        {
            new StartProcessParameterSpec(StartProcessParameter.FilePath, false, "FilePath", "PSPath", "Path"),
            new StartProcessParameterSpec(StartProcessParameter.ArgumentList, false, "ArgumentList", "Args"),
            new StartProcessParameterSpec(StartProcessParameter.Credential, false, "Credential", "RunAs"),
            new StartProcessParameterSpec(StartProcessParameter.WorkingDirectory, false, "WorkingDirectory"),
            new StartProcessParameterSpec(StartProcessParameter.LoadUserProfile, true, "LoadUserProfile", "Lup"),
            new StartProcessParameterSpec(StartProcessParameter.NoNewWindow, true, "NoNewWindow", "nnw"),
            new StartProcessParameterSpec(StartProcessParameter.PassThru, true, "PassThru"),
            new StartProcessParameterSpec(StartProcessParameter.RedirectStandardError, false, "RedirectStandardError", "RSE"),
            new StartProcessParameterSpec(StartProcessParameter.RedirectStandardInput, false, "RedirectStandardInput", "RSI"),
            new StartProcessParameterSpec(StartProcessParameter.RedirectStandardOutput, false, "RedirectStandardOutput", "RSO"),
            new StartProcessParameterSpec(StartProcessParameter.Verb, false, "Verb"),
            new StartProcessParameterSpec(StartProcessParameter.WindowStyle, false, "WindowStyle"),
            new StartProcessParameterSpec(StartProcessParameter.Wait, true, "Wait"),
            new StartProcessParameterSpec(StartProcessParameter.UseNewEnvironment, true, "UseNewEnvironment"),
            new StartProcessParameterSpec(StartProcessParameter.Environment, false, "Environment"),
            new StartProcessParameterSpec(StartProcessParameter.Verbose, true, "Verbose", "vb"),
            new StartProcessParameterSpec(StartProcessParameter.Debug, true, "Debug", "db"),
            new StartProcessParameterSpec(StartProcessParameter.ErrorAction, false, "ErrorAction", "ea"),
            new StartProcessParameterSpec(StartProcessParameter.WarningAction, false, "WarningAction", "wa"),
            new StartProcessParameterSpec(StartProcessParameter.InformationAction, false, "InformationAction", "infa"),
            new StartProcessParameterSpec(StartProcessParameter.ProgressAction, false, "ProgressAction", "proga"),
            new StartProcessParameterSpec(StartProcessParameter.ErrorVariable, false, "ErrorVariable", "ev"),
            new StartProcessParameterSpec(StartProcessParameter.WarningVariable, false, "WarningVariable", "wv"),
            new StartProcessParameterSpec(StartProcessParameter.InformationVariable, false, "InformationVariable", "iv"),
            new StartProcessParameterSpec(StartProcessParameter.OutVariable, false, "OutVariable", "ov"),
            new StartProcessParameterSpec(StartProcessParameter.OutBuffer, false, "OutBuffer", "ob"),
            new StartProcessParameterSpec(StartProcessParameter.PipelineVariable, false, "PipelineVariable", "pv"),
            new StartProcessParameterSpec(StartProcessParameter.WhatIf, true, "WhatIf", "wi"),
            new StartProcessParameterSpec(StartProcessParameter.Confirm, true, "Confirm", "cf"),
        };

        /// <summary>
        /// Rewrite a bare managed shell command to launch termx-relay.
        /// </summary>
        /// <param name="line">Original input line, exactly as typed.</param>
        /// <param name="runspace">Runspace used to resolve the application.</param>
        /// <param name="rewritten">Relay command line when the input is rewritten.</param>
        /// <returns>True when the line must run through termx-relay.</returns>
        internal static bool TryRewrite(string line, Runspace runspace, out string rewritten)
        {
            rewritten = null;
            if (runspace == null
                || runspace is not LocalRunspace
                || string.IsNullOrWhiteSpace(line))
            {
                return false;
            }

            // A redirected stdin is not an interactive terminal session.
            if (Console.IsInputRedirected)
            {
                return false;
            }

            if (!TryGetBareShellName(line, out string name)
                || name.Contains('/')
                || name.Contains('\\')
                || !s_managedShells.Contains(name))
            {
                return false;
            }

            string relayPath = Environment.GetEnvironmentVariable(RelayPathVariable);
            string configDir = Environment.GetEnvironmentVariable(ConfigDirVariable);
            string sessionId = Environment.GetEnvironmentVariable(SessionIdVariable);
            string runtimeId = Environment.GetEnvironmentVariable(RuntimeIdVariable);
            if (string.IsNullOrWhiteSpace(relayPath)
                || string.IsNullOrWhiteSpace(configDir)
                || string.IsNullOrWhiteSpace(sessionId))
            {
                // Do not pretend a native nested shell is isolated. Warn once;
                // the command still runs normally so the shell stays usable.
                if (!s_missingRelayWarned)
                {
                    s_missingRelayWarned = true;
                    Console.Error.WriteLine(
                        "termx: relay 未配置，子 shell 以 native 方式运行 / "
                        + "relay is not configured; child shell runs as native");
                }

                return false;
            }

            // Only a real application is taken over; aliases, functions and
            // scripts that happen to share the name keep their normal behavior.
            ApplicationInfo application = ResolveApplication(runspace, name);
            if (application == null || string.IsNullOrEmpty(application.Path))
            {
                return false;
            }

            // The application lookup above ignores shadowing. Confirm that the
            // name actually resolves to that same application at call time.
            CommandInfo effective = ResolveEffectiveCommand(runspace, name);
            if (!(effective is ApplicationInfo effectiveApplication)
                || !string.Equals(effectiveApplication.Path, application.Path, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            bool managedRuntime = !string.IsNullOrWhiteSpace(runtimeId)
                && (name.Equals("pwsh", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("pwsh.exe", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("powershell", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("powershell.exe", StringComparison.OrdinalIgnoreCase));

            rewritten = "& "
                + Quote(relayPath)
                + " --config-dir "
                + Quote(configDir)
                + " --parent "
                + Quote(sessionId)
                + (managedRuntime ? " --runtime " + Quote(runtimeId) : string.Empty)
                + " -- "
                + Quote(application.Path);
            return true;
        }

        /// <summary>
        /// 改写会继承父控制台的 <c>Start-Process</c> 为 detach 的 relay child
        /// 会话。Windows 仅 <c>-NoNewWindow</c> 为真时继承父 console；Unix 对真实
        /// 应用默认 UseShellExecute=false、继承 stdio，因此无需 <c>-NoNewWindow</c>。
        /// 内置别名 <c>start</c> 与 <c>saps</c> 仍解析到内置 cmdlet 时才接管。
        /// 输出流均重定向、参数冲突或未带 <c>-Wait</c> 时保持原命令不变；
        /// 复杂语句/splatting/动态开关值等无法静态判定的形式走显式降级。
        /// </summary>
        /// <param name="line">Original input line.</param>
        /// <param name="runspace">Runspace used to resolve the cmdlet.</param>
        /// <param name="rewritten">Relay command line when rewritten.</param>
        /// <returns>True when the line must run through termx-relay.</returns>
        internal static bool TryRewriteStartProcess(string line, Runspace runspace, out string rewritten)
        {
            rewritten = null;
            if (runspace == null
                || runspace is not LocalRunspace
                || string.IsNullOrWhiteSpace(line))
            {
                return false;
            }

            ScriptBlockAst script = Parser.ParseInput(line, out _, out ParseError[] errors);
            if (errors.Length != 0 || script?.EndBlock?.Statements == null)
            {
                return false;
            }

            if (!TryGetSimpleStartProcessCommand(script, out CommandAst command))
            {
                return TryDegradeComplexStartProcess(script, runspace);
            }

            if (!IsStartProcessCommand(runspace, command.GetCommandName()))
            {
                return false;
            }

            return TryRewriteSimpleStartProcess(line, command, out rewritten);
        }

        /// <summary>
        /// 处理顶层单条 Start-Process：Invalid 静默跳过，Uncertain 走统一降级，
        /// Ok 进入平台矩阵。
        /// </summary>
        private static bool TryRewriteSimpleStartProcess(
            string line,
            CommandAst command,
            out string rewritten)
        {
            rewritten = null;
            StartProcessParseStatus status =
                TryParseStartProcessArguments(command, out StartProcessArguments arguments);
            if (status == StartProcessParseStatus.Invalid)
            {
                // 未知/歧义/重复参数等由 PowerShell 自身报错不执行，不误标降级。
                return false;
            }

            if (status == StartProcessParseStatus.Uncertain)
            {
                return DegradeUncertainStartProcess(arguments);
            }

            return TryRewriteParsedStartProcess(line, arguments, out rewritten);
        }

        /// <summary>
        /// 参数无法静态判定（splatting/动态开关值）时：WhatIf 真不执行不标；
        /// 仅当可能继承父 console 才标不确定并按 Confirm/静态原因告警。
        /// </summary>
        private static bool DegradeUncertainStartProcess(StartProcessArguments arguments)
        {
            TryDegradeStartProcessCommand(arguments);
            return false;
        }

        /// <summary>
        /// 无法静态改写/判定时的统一降级：WhatIf 真（不执行）直接放过；
        /// 仅当可能继承父 console 时标当前命令不确定并按 Confirm 或静态原因告警。
        /// 返回是否实际标记。
        /// </summary>
        private static bool TryDegradeStartProcessCommand(StartProcessArguments arguments)
        {
            if (arguments.IsSwitchTrue(StartProcessParameter.WhatIf)
                || !MayInheritParentConsole(arguments))
            {
                return false;
            }

            ConsoleHost.MarkOutputUncertain();
            if (arguments.IsSwitchTrue(StartProcessParameter.Confirm))
            {
                WarnConfirmNotIsolated();
            }
            else
            {
                WarnStaticNotIsolated();
            }

            return true;
        }

        /// <summary>
        /// 扫描命令行（含嵌套脚本块，排除函数/类型定义体）中的 Start-Process：
        /// 结构无法改写时，若确有内置 Start-Process 且可能继承父 console，显式降级。
        /// 控制流分支不判断条件真假（保守降级）；Invalid 参数与遮蔽命令不标。
        /// </summary>
        private static bool TryDegradeComplexStartProcess(ScriptBlockAst script, Runspace runspace)
        {
            foreach (Ast ast in script.FindAll(node => node is CommandAst, true))
            {
                if (IsInsideDefinition(ast))
                {
                    continue;
                }

                CommandAst command = (CommandAst)ast;
                if (!IsStartProcessCommand(runspace, command.GetCommandName()))
                {
                    continue;
                }

                StartProcessParseStatus status =
                    TryParseStartProcessArguments(command, out StartProcessArguments arguments);
                if (status != StartProcessParseStatus.Invalid
                    && TryDegradeStartProcessCommand(arguments))
                {
                    break;
                }
            }

            return false;
        }

        /// <summary>
        /// 函数/类型定义体只声明不执行，扫描时排除。
        /// </summary>
        private static bool IsInsideDefinition(Ast ast)
        {
            for (Ast parent = ast.Parent; parent != null; parent = parent.Parent)
            {
                if (parent is FunctionDefinitionAst || parent is TypeDefinitionAst)
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// 按平台矩阵决定是否接管已解析的 Start-Process：WhatIf 真不执行直接放过；
        /// Confirm 真可能确认后执行，按可能继承父 console 走显式降级；冲突/不支持/
        /// 会忽略 CreateNoWindow 的参数保持原样；输出流均重定向时无父控制台输出，
        /// 不接管也不标降级；未带 <c>-Wait</c> 时不接管并显式降级；PassThru 需真实
        /// Process 对象，无法搬进 child 会话时显式标不确定并告警。
        /// </summary>
        private static bool TryRewriteParsedStartProcess(
            string line,
            StartProcessArguments arguments,
            out string rewritten)
        {
            rewritten = null;
            if (arguments.IsSwitchTrue(StartProcessParameter.WhatIf))
            {
                return false;
            }

            if (arguments.IsSwitchTrue(StartProcessParameter.Confirm))
            {
                TryDegradeStartProcessCommand(arguments);
                return false;
            }

            if (!IsInheritanceForm(arguments)
                || HasOutputRedirectsCoveringConsole(arguments))
            {
                return false;
            }

            // 会继承父 console 的形式未带 -Wait（缺省或 -Wait:$false）：保持原命令，
            // 显式标当前命令输出不确定并一次性告警。该分支先于 -PassThru 降级，
            // 两者同时出现时只发无 -Wait 警告。
            if (!arguments.IsSwitchTrue(StartProcessParameter.Wait))
            {
                ConsoleHost.MarkOutputUncertain();
                WarnNoWaitNotIsolated();
                return false;
            }

            // -PassThru must hand the caller a real Process object, so the
            // command cannot move into a detached child session. It runs in
            // place (history keeps the original line) and the current command
            // is declared output-uncertain: without isolation its output may
            // still reach the parent session.
            if (arguments.IsSwitchTrue(StartProcessParameter.PassThru))
            {
                ConsoleHost.MarkOutputUncertain();
                WarnPassThruNotIsolated();
                return false;
            }

            return TryBuildStartProcessRelayLine(line, out rewritten);
        }

        /// <summary>
        /// 静态可判定的“会继承父 console”平台形式：Windows 仅 NoNewWindow 真
        /// 且无 WindowStyle/Verb/Credential；Unix 无 Verb/WindowStyle/Credential。
        /// </summary>
        private static bool IsInheritanceForm(StartProcessArguments arguments)
        {
            if (HasNonInheritingParameters(arguments))
            {
                return false;
            }

            if (!OperatingSystem.IsWindows())
            {
                return true;
            }

            return arguments.IsSwitchTrue(StartProcessParameter.NoNewWindow);
        }

        /// <summary>
        /// 无法静态判定（复杂语句/splatting/动态开关）时是否仍可能继承父 console：
        /// WhatIf 真表示不执行，直接排除；Windows 仅 NoNewWindow 为真/未知或
        /// splatting 可注入；Unix 默认继承。已知冲突/凭据参数或两路输出均重定向
        /// 时可排除。
        /// </summary>
        private static bool MayInheritParentConsole(StartProcessArguments arguments)
        {
            if (arguments.IsSwitchTrue(StartProcessParameter.WhatIf)
                || HasNonInheritingParameters(arguments)
                || HasOutputRedirectsCoveringConsole(arguments))
            {
                return false;
            }

            if (!OperatingSystem.IsWindows())
            {
                return true;
            }

            return arguments.IsSwitchTrue(StartProcessParameter.NoNewWindow)
                || arguments.IsSwitchUnknown(StartProcessParameter.NoNewWindow)
                || arguments.Splatting;
        }

        /// <summary>
        /// 与父 console 继承无关、会交给 PowerShell 原生报错或新建窗口的参数。
        /// </summary>
        private static bool HasNonInheritingParameters(StartProcessArguments arguments)
        {
            return arguments.Has(StartProcessParameter.WindowStyle)
                || arguments.Has(StartProcessParameter.Verb)
                || arguments.Has(StartProcessParameter.Credential);
        }

        /// <summary>
        /// RSO/RSE 同时存在时直系子进程不写父 console（RSI 不参与判定）。
        /// </summary>
        private static bool HasOutputRedirectsCoveringConsole(StartProcessArguments arguments)
        {
            return arguments.Has(StartProcessParameter.RedirectStandardOutput)
                && arguments.Has(StartProcessParameter.RedirectStandardError);
        }

        /// <summary>
        /// 构造 detach relay 命令行；已决定需要隔离但 relay/配置/父会话/host
        /// 缺失时显式标不确定并一次性告警，不静默放行。
        /// </summary>
        private static bool TryBuildStartProcessRelayLine(string line, out string rewritten)
        {
            rewritten = null;
            string relayPath = Environment.GetEnvironmentVariable(RelayPathVariable);
            string configDir = Environment.GetEnvironmentVariable(ConfigDirVariable);
            string sessionId = Environment.GetEnvironmentVariable(SessionIdVariable);
            string host = Environment.ProcessPath ?? CurrentProcessPath();
            if (string.IsNullOrWhiteSpace(relayPath)
                || string.IsNullOrWhiteSpace(configDir)
                || string.IsNullOrWhiteSpace(sessionId)
                || string.IsNullOrWhiteSpace(host))
            {
                ConsoleHost.MarkOutputUncertain();
                WarnStartProcessRelayMissing();
                return false;
            }

            string encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(line));
            rewritten = "& "
                + Quote(relayPath)
                + " --detach --native --allow-resource --config-dir "
                + Quote(configDir)
                + " --parent "
                + Quote(sessionId)
                + " -- "
                + Quote(host)
                + " -NoLogo -NoProfile -EncodedCommand "
                + Quote(encoded);
            return true;
        }

        /// <summary>
        /// Start-Process 参数解析结果：Ok=可静态判定；Uncertain=splatting 或
        /// 非字面量开关值；Invalid=未知/歧义/重复参数（PowerShell 自身报错不执行）。
        /// </summary>
        private enum StartProcessParseStatus
        {
            Ok,
            Uncertain,
            Invalid,
        }

        /// <summary>
        /// 已解析的 Start-Process 参数：记录出现过的参数、开关真值与无法判定的开关。
        /// </summary>
        private sealed class StartProcessArguments
        {
            private readonly HashSet<StartProcessParameter> _present =
                new HashSet<StartProcessParameter>();

            private readonly HashSet<StartProcessParameter> _switchTrue =
                new HashSet<StartProcessParameter>();

            private readonly HashSet<StartProcessParameter> _switchUnknown =
                new HashSet<StartProcessParameter>();

            internal bool Splatting { get; set; }

            internal bool HasUnknownSwitch
            {
                get { return _switchUnknown.Count > 0; }
            }

            internal bool Has(StartProcessParameter parameter)
            {
                return _present.Contains(parameter);
            }

            internal bool IsSwitchTrue(StartProcessParameter parameter)
            {
                return _switchTrue.Contains(parameter);
            }

            internal bool IsSwitchUnknown(StartProcessParameter parameter)
            {
                return _switchUnknown.Contains(parameter);
            }

            internal bool TryAdd(StartProcessParameterSpec spec, CommandParameterAst parameter)
            {
                if (!_present.Add(spec.Parameter))
                {
                    return false;
                }

                if (!spec.IsSwitch)
                {
                    return true;
                }

                bool value;
                if (!TryGetSwitchValue(parameter, out value))
                {
                    _switchUnknown.Add(spec.Parameter);
                    return true;
                }

                if (value)
                {
                    _switchTrue.Add(spec.Parameter);
                }

                return true;
            }
        }

        /// <summary>
        /// 解析 Start-Process 命令的参数元素：未知/歧义/重复参数为 Invalid；
        /// splatting 与非字面量开关值为 Uncertain（继续收集其余静态参数用于判定）。
        /// </summary>
        private static StartProcessParseStatus TryParseStartProcessArguments(
            CommandAst command,
            out StartProcessArguments arguments)
        {
            arguments = null;
            StartProcessArguments parsed = new StartProcessArguments();
            foreach (CommandElementAst element in command.CommandElements)
            {
                if (element is VariableExpressionAst variable && variable.Splatted)
                {
                    parsed.Splatting = true;
                    continue;
                }

                CommandParameterAst parameter = element as CommandParameterAst;
                if (parameter == null)
                {
                    continue;
                }

                StartProcessParameterSpec spec;
                if (!TryResolveStartProcessParameter(parameter.ParameterName, out spec)
                    || !parsed.TryAdd(spec, parameter))
                {
                    return StartProcessParseStatus.Invalid;
                }
            }

            arguments = parsed;
            return parsed.Splatting || parsed.HasUnknownSwitch
                ? StartProcessParseStatus.Uncertain
                : StartProcessParseStatus.Ok;
        }

        /// <summary>
        /// 按 PowerShell 绑定规则解析参数名：大小写不敏感，精确名/别名优先，
        /// 其次匹配唯一规范参数的无歧义前缀（别名与规范名同属一个参数不算歧义）。
        /// </summary>
        private static bool TryResolveStartProcessParameter(
            string typedName,
            out StartProcessParameterSpec resolved)
        {
            resolved = null;
            if (string.IsNullOrEmpty(typedName))
            {
                return false;
            }

            if (TryFindExactStartProcessParameter(typedName, out resolved))
            {
                return true;
            }

            return TryFindPrefixStartProcessParameter(typedName, out resolved);
        }

        /// <summary>
        /// 精确匹配规范名或别名（优先于前缀）。
        /// </summary>
        private static bool TryFindExactStartProcessParameter(
            string typedName,
            out StartProcessParameterSpec resolved)
        {
            foreach (StartProcessParameterSpec spec in s_startProcessParameterSpecs)
            {
                foreach (string name in spec.Names)
                {
                    if (name.Equals(typedName, StringComparison.OrdinalIgnoreCase))
                    {
                        resolved = spec;
                        return true;
                    }
                }
            }

            resolved = null;
            return false;
        }

        /// <summary>
        /// 匹配唯一规范参数的无歧义前缀；跨参数命中即视为歧义（返回 false）。
        /// </summary>
        private static bool TryFindPrefixStartProcessParameter(
            string typedName,
            out StartProcessParameterSpec resolved)
        {
            resolved = null;
            foreach (StartProcessParameterSpec spec in s_startProcessParameterSpecs)
            {
                if (!MatchesParameterPrefix(spec, typedName))
                {
                    continue;
                }

                if (resolved != null && resolved.Parameter != spec.Parameter)
                {
                    resolved = null;
                    return false;
                }

                resolved = spec;
            }

            return resolved != null;
        }

        /// <summary>
        /// 参数的任一规范名/别名是否以输入前缀开头。
        /// </summary>
        private static bool MatchesParameterPrefix(StartProcessParameterSpec spec, string typedName)
        {
            foreach (string name in spec.Names)
            {
                if (name.StartsWith(typedName, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// 解析开关值：缺省为 true，<c>:$true</c>/<c>:$false</c> 为字面量布尔；
        /// 其它表达式（如 <c>:$x</c>）返回 false，由调用方记为未知开关（Uncertain）。
        /// </summary>
        private static bool TryGetSwitchValue(CommandParameterAst parameter, out bool value)
        {
            value = true;
            if (parameter.Argument == null)
            {
                return true;
            }

            VariableExpressionAst variable = parameter.Argument as VariableExpressionAst;
            if (variable == null
                || variable.Splatted
                || !variable.VariablePath.IsUnqualified)
            {
                return false;
            }

            string name = variable.VariablePath.UnqualifiedPath;
            if (name.Equals("true", StringComparison.OrdinalIgnoreCase))
            {
                value = true;
                return true;
            }

            if (name.Equals("false", StringComparison.OrdinalIgnoreCase))
            {
                value = false;
                return true;
            }

            return false;
        }

        /// <summary>
        /// Resolve a typed command name to the built-in <c>Start-Process</c>
        /// cmdlet. Alias chains are walked through <see cref="AliasInfo"/>;
        /// only the cmdlet name and its built-in aliases are eligible, so a
        /// session-defined alias/function can never take over the rewrite.
        /// </summary>
        /// <param name="runspace">Runspace used for command discovery.</param>
        /// <param name="name">Typed command name, possibly an alias.</param>
        /// <returns>True when the name is the built-in Start-Process cmdlet.</returns>
        private static bool IsStartProcessCommand(Runspace runspace, string name)
        {
            if (string.IsNullOrEmpty(name))
            {
                return false;
            }

            // The rewritten line is re-run verbatim in a fresh -NoProfile
            // host, where a session-defined alias/function does not exist.
            bool builtinName = name.Equals(StartProcessCmdletName, StringComparison.OrdinalIgnoreCase)
                || s_startProcessAliases.Contains(name);
            if (!builtinName)
            {
                return false;
            }

            CommandInfo effective = ResolveEffectiveCommand(runspace, name);
            if (effective == null)
            {
                // Discovery can be unavailable/lazy before the management
                // module is imported; only then fall back to the built-in
                // cmdlet name and two default aliases.
                return name.Equals(StartProcessCmdletName, StringComparison.OrdinalIgnoreCase)
                    || s_startProcessAliases.Contains(name);
            }

            string definition = null;
            for (int depth = 0; effective is AliasInfo alias && depth < MaxAliasDepth; depth++)
            {
                // ResolvedCommand can be null until the target cmdlet has been
                // looked up once in this session, so fall back to resolving the
                // alias definition through the same discovery path.
                definition = alias.Definition;
                effective = alias.ResolvedCommand ?? ResolveEffectiveCommand(runspace, alias.Definition);
            }

            if (effective == null)
            {
                // 初始解析到 AliasInfo 但目标暂不可解析（例如管理模块尚未加载）：
                // 仅别名定义直接指向内置 Start-Process 才接受；Set-Alias start
                // NoSuchCmd 之类的失败别名不接管。
                return definition != null
                    && definition.Equals(StartProcessCmdletName, StringComparison.OrdinalIgnoreCase);
            }

            return effective is CmdletInfo cmdlet
                && cmdlet.Name.Equals(StartProcessCmdletName, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Tell the user once that <c>Start-Process -PassThru</c> could not be
        /// isolated, so its output may still reach the parent session.
        /// 平台条件文案：Windows 为 -NoNewWindow -PassThru，Unix 不带 NoNewWindow。
        /// </summary>
        private static void WarnPassThruNotIsolated()
        {
            if (s_passThruWarned)
            {
                return;
            }

            s_passThruWarned = true;
            string message = OperatingSystem.IsWindows()
                ? "termx: -NoNewWindow -PassThru 无法隔离，子进程输出可能污染父会话 / "
                    + "-NoNewWindow -PassThru is not isolated; child output may pollute the parent session"
                : "termx: Start-Process -PassThru 无法隔离，子进程输出可能污染父会话 / "
                    + "Start-Process -PassThru is not isolated; child output may pollute the parent session";
            Console.Error.WriteLine(message);
        }

        /// <summary>
        /// 会继承父 console 的 Start-Process 未带 -Wait 时一次性告警：不改写为
        /// child 会话（避免后台输出丢失），因此子进程仍以 native 方式运行。
        /// </summary>
        private static void WarnNoWaitNotIsolated()
        {
            if (s_noWaitWarned)
            {
                return;
            }

            s_noWaitWarned = true;
            Console.Error.WriteLine(
                "termx: Start-Process 未带 -Wait 时无法可靠隔离，子进程仍以 native 方式运行且输出可能污染父会话 / "
                + "Start-Process without -Wait is not reliably isolated; child output may pollute the parent session");
        }

        /// <summary>
        /// Start-Process 有效但无法静态隔离（复杂语句/splatting/动态开关）时
        /// 一次性告警：子进程保持 native 运行，输出可能污染父会话。
        /// </summary>
        private static void WarnStaticNotIsolated()
        {
            if (s_staticIsolationWarned)
            {
                return;
            }

            s_staticIsolationWarned = true;
            Console.Error.WriteLine(
                "termx: Start-Process 语句无法静态隔离，子进程仍以 native 方式运行且输出可能污染父会话 / "
                + "Start-Process invocation cannot be isolated statically; child output may pollute the parent session");
        }

        /// <summary>
        /// Start-Process -Confirm 真且可能继承父 console 时一次性告警：
        /// 确认后仍以 native 运行，输出可能污染父会话。
        /// </summary>
        private static void WarnConfirmNotIsolated()
        {
            if (s_confirmWarned)
            {
                return;
            }

            s_confirmWarned = true;
            Console.Error.WriteLine(
                "termx: Start-Process -Confirm 无法静态隔离，子进程仍以 native 方式运行且输出可能污染父会话 / "
                + "Start-Process with -Confirm cannot be isolated statically; child output may pollute the parent session");
        }

        /// <summary>
        /// 已决定需要隔离的 Start-Process 缺少 relay/配置/父会话时一次性告警：
        /// 不复用 bare shell 的 relay 未配置标志。
        /// </summary>
        private static void WarnStartProcessRelayMissing()
        {
            if (s_startProcessMissingRelayWarned)
            {
                return;
            }

            s_startProcessMissingRelayWarned = true;
            Console.Error.WriteLine(
                "termx: relay 未配置，Start-Process 无法隔离，子进程仍以 native 方式运行且输出可能污染父会话 / "
                + "relay is not configured; Start-Process cannot be isolated and child output may pollute the parent session");
        }

        /// <summary>
        /// 仅当顶层是单条前台命令、无重定向且无 &amp; 调用运算符时返回其 CommandAst。
        /// </summary>
        /// <param name="script">已解析的脚本 AST。</param>
        /// <param name="command">顶层单条命令 AST。</param>
        /// <returns>True when the line is exactly one simple foreground command.</returns>
        private static bool TryGetSimpleStartProcessCommand(ScriptBlockAst script, out CommandAst command)
        {
            command = null;
            if (script?.EndBlock?.Statements == null
                || script.EndBlock.Statements.Count != 1)
            {
                return false;
            }

            if (!(script.EndBlock.Statements[0] is PipelineAst pipeline)
                || pipeline.Background
                || pipeline.PipelineElements.Count != 1
                || !(pipeline.PipelineElements[0] is CommandAst parsed)
                || parsed.Redirections.Count != 0
                || parsed.InvocationOperator != TokenKind.Unknown)
            {
                return false;
            }

            command = parsed;
            return true;
        }

        /// <summary>
        /// Extract the command name only when the line is exactly one bare
        /// pipeline with one command and no arguments.
        /// </summary>
        /// <param name="line">Input line to parse.</param>
        /// <param name="name">Bare command name.</param>
        /// <returns>True when the line is a single bare command.</returns>
        private static bool TryGetBareShellName(string line, out string name)
        {
            name = null;
            ScriptBlockAst script = Parser.ParseInput(line, out _, out ParseError[] errors);
            if (errors.Length != 0
                || script?.EndBlock?.Statements == null
                || script.EndBlock.Statements.Count != 1)
            {
                return false;
            }

            if (!(script.EndBlock.Statements[0] is PipelineAst pipeline)
                || pipeline.Background
                || pipeline.PipelineElements.Count != 1
                || !(pipeline.PipelineElements[0] is CommandAst command))
            {
                return false;
            }

            // "pwsh arg", "pwsh | ...", "pwsh > file" and "& pwsh" are not a
            // bare interactive command; only the naked name is rewritten.
            if (command.CommandElements.Count != 1
                || command.Redirections.Count != 0
                || command.InvocationOperator != TokenKind.Unknown)
            {
                return false;
            }

            name = command.GetCommandName();
            return !string.IsNullOrEmpty(name);
        }

        /// <summary>
        /// Resolve the command to an application, never an alias/function/script.
        /// </summary>
        /// <param name="runspace">Runspace used for command discovery.</param>
        /// <param name="name">Bare command name.</param>
        /// <returns>The application, or null when it is not an application.</returns>
        private static ApplicationInfo ResolveApplication(Runspace runspace, string name)
        {
            try
            {
                return runspace.SessionStateProxy.InvokeCommand.GetCommand(name, CommandTypes.Application)
                    as ApplicationInfo;
            }
            catch
            {
                // Command discovery failure is not a rewrite decision.
                return null;
            }
        }

        /// <summary>
        /// Resolve the command the way the engine would (all command types),
        /// so a shadowing alias/function prevents relay takeover.
        /// </summary>
        /// <param name="runspace">Runspace used for command discovery.</param>
        /// <param name="name">Bare command name.</param>
        /// <returns>The effective command, or null when discovery fails.</returns>
        private static CommandInfo ResolveEffectiveCommand(Runspace runspace, string name)
        {
            try
            {
                return runspace.SessionStateProxy.InvokeCommand.GetCommand(name, CommandTypes.All);
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// Current host executable; falls back for hosts where
        /// <see cref="Environment.ProcessPath"/> is unavailable.
        /// </summary>
        /// <returns>Executable path, or null when discovery fails.</returns>
        private static string CurrentProcessPath()
        {
            try
            {
                return Process.GetCurrentProcess().MainModule?.FileName;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// Quote a value as a PowerShell single-quoted string.
        /// </summary>
        /// <param name="value">Raw value.</param>
        /// <returns>Quoted literal with embedded single quotes escaped.</returns>
        private static string Quote(string value)
        {
            return "'" + value.Replace("'", "''") + "'";
        }
    }
}
