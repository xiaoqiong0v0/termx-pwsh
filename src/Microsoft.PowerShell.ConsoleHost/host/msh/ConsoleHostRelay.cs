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
        /// Rewrite <c>Start-Process -NoNewWindow</c> into a detached relay child
        /// session. That form inherits the parent console and can write to the
        /// parent PTY after the originating command has finished.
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
                || string.IsNullOrWhiteSpace(line)
                || !TryGetStartProcessCommand(line, out CommandAst command))
            {
                return false;
            }

            // Keep object/file redirection semantics untouched: those paths do
            // not inherit the parent console, and rewriting them would change
            // the pipeline result the caller can observe.
            if (HasParameter(command, "PassThru")
                || HasParameter(command, "RedirectStandardOutput")
                || HasParameter(command, "RedirectStandardError")
                || HasParameter(command, "RedirectStandardInput")
                || HasParameter(command, "WhatIf")
                || HasParameter(command, "Confirm")
                || !HasParameter(command, "NoNewWindow"))
            {
                return false;
            }

            string name = command.GetCommandName();
            if (!string.Equals(name, "Start-Process", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            // If discovery is available, keep aliases/functions out. It can be
            // null before the management module is imported; the exact literal
            // name above still identifies the built-in cmdlet.
            CommandInfo effective = ResolveEffectiveCommand(runspace, name);
            if (effective != null
                && (!(effective is CmdletInfo cmdlet)
                    || !cmdlet.Name.Equals("Start-Process", StringComparison.OrdinalIgnoreCase)))
            {
                return false;
            }

            string relayPath = Environment.GetEnvironmentVariable(RelayPathVariable);
            string configDir = Environment.GetEnvironmentVariable(ConfigDirVariable);
            string sessionId = Environment.GetEnvironmentVariable(SessionIdVariable);
            string host = Environment.ProcessPath ?? CurrentProcessPath();
            if (string.IsNullOrWhiteSpace(relayPath)
                || string.IsNullOrWhiteSpace(configDir)
                || string.IsNullOrWhiteSpace(sessionId)
                || string.IsNullOrWhiteSpace(host))
            {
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
        /// Parse a line that is exactly one non-background command.
        /// </summary>
        /// <param name="line">Input line.</param>
        /// <param name="command">Parsed command AST.</param>
        /// <returns>True when the line is one foreground command.</returns>
        private static bool TryGetStartProcessCommand(string line, out CommandAst command)
        {
            command = null;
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
        /// Check whether a command has a named parameter; PowerShell allows
        /// unambiguous prefixes, so exact and prefix matches are accepted.
        /// </summary>
        /// <param name="command">Parsed command.</param>
        /// <param name="name">Canonical parameter name.</param>
        /// <returns>True when the parameter is present.</returns>
        private static bool HasParameter(CommandAst command, string name)
        {
            foreach (CommandElementAst element in command.CommandElements)
            {
                if (element is CommandParameterAst parameter
                    && name.StartsWith(parameter.ParameterName, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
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
