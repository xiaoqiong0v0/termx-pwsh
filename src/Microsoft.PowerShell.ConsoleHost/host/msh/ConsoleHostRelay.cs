// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Management.Automation;
using System.Management.Automation.Language;
using System.Management.Automation.Runspaces;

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
