// SPDX-License-Identifier: BSD-3-Clause
// SPDX-FileCopyrightText: Silicon Laboratories Inc. <https://www.silabs.com>
// SPDX-FileCopyrightText: Silicon Laboratories Inc. <https://z-wavealliance.org>
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Text.RegularExpressions;
using System.Threading;

namespace Zats.Services
{
    /// <summary>
    /// Captures one Simplicity Commander RTT console per 700/800 probe into the test-case report folder.
    /// </summary>
    public class RttLogManager
    {
        private const int ReconnectDelayMs = 750;
        private const int MaxQuickFailures = 8;
        private const int QuickFailureThresholdMs = 2000;

        private static readonly Regex ProbeArgument = new Regex(
            @"(?:--serialno|-s|--ip)\s+(\S+)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static RttLogManager _active;

        private readonly object _gate = new object();
        private readonly Dictionary<string, RttSession> _sessions = new Dictionary<string, RttSession>(StringComparer.OrdinalIgnoreCase);
        private readonly Action<bool, string> _logAction;
        private readonly string _commanderPath;
        private string _logDirectory;

        public RttLogManager(string commanderPath, Action<bool, string> logAction)
        {
            _commanderPath = commanderPath;
            _logAction = logAction ?? ((ok, message) => { });
        }

        public void Start(IEnumerable<DeviceHostClient> hosts, string logDirectory)
        {
            StopAll();
            if (string.IsNullOrEmpty(_commanderPath) || !File.Exists(_commanderPath))
            {
                _logAction(false, "RTT capture skipped: commander.exe was not found");
                return;
            }
            if (string.IsNullOrEmpty(logDirectory))
            {
                _logAction(false, "RTT capture skipped: test case log folder is missing");
                return;
            }

            Directory.CreateDirectory(logDirectory);
            _logDirectory = logDirectory;
            lock (_gate)
            {
                _active = this;
                if (hosts == null)
                {
                    return;
                }
                foreach (var client in hosts)
                {
                    if (!TryGetProbe(client, out string probeKey, out string connectArgs))
                    {
                        continue;
                    }
                    if (_sessions.ContainsKey(probeKey))
                    {
                        continue;
                    }
                    var logPath = BuildLogPath(client.Host, probeKey);
                    var session = new RttSession(_commanderPath, probeKey, connectArgs, logPath, _logAction);
                    _sessions.Add(probeKey, session);
                    session.Start();
                    _logAction(true, $"RTT capture started for {probeKey}: {logPath}");
                }
            }
        }

        public void StopAll()
        {
            List<RttSession> sessions;
            lock (_gate)
            {
                if (_active == this)
                {
                    _active = null;
                }
                sessions = new List<RttSession>(_sessions.Values);
                _sessions.Clear();
            }
            foreach (var session in sessions)
            {
                session.Stop();
            }
            if (sessions.Count > 0)
            {
                _logAction(true, "RTT capture stopped");
            }
        }

        /// <summary>
        /// Stops RTT for each probe named in a commander command so that command can lock the adapter.
        /// Other devices keep their RTT sessions.
        /// </summary>
        public static void StopForCommanderArgs(string args)
        {
            ForEachProbe(args, (manager, probeKey) => manager.StopProbe(probeKey));
        }

        public static void StartForCommanderArgs(string args)
        {
            ForEachProbe(args, (manager, probeKey) => manager.StartProbe(probeKey));
        }

        private static void ForEachProbe(string args, Action<RttLogManager, string> action)
        {
            var active = _active;
            if (active == null || string.IsNullOrEmpty(args))
            {
                return;
            }
            foreach (Match match in ProbeArgument.Matches(args))
            {
                action(active, match.Groups[1].Value);
            }
        }

        private void StopProbe(string probeKey)
        {
            if (string.IsNullOrEmpty(probeKey))
            {
                return;
            }
            RttSession session;
            lock (_gate)
            {
                _sessions.TryGetValue(probeKey, out session);
            }
            if (session == null)
            {
                return;
            }
            session.Stop();
            _logAction(true, $"RTT capture stopped for {probeKey}");
        }

        private void StartProbe(string probeKey)
        {
            if (string.IsNullOrEmpty(probeKey))
            {
                return;
            }
            RttSession session;
            lock (_gate)
            {
                _sessions.TryGetValue(probeKey, out session);
            }
            if (session == null)
            {
                return;
            }
            session.Start();
            _logAction(true, $"RTT capture started for {probeKey}");
        }

        private string BuildLogPath(DeviceHost host, string probeKey)
        {
            var alias = string.IsNullOrEmpty(host.Alias) ? "device" : host.Alias;
            var fileName = SanitizeFileName($"{probeKey}_{alias}.rtt.log");
            return Path.Combine(_logDirectory, fileName);
        }

        private static string SanitizeFileName(string name)
        {
            foreach (var invalid in Path.GetInvalidFileNameChars())
            {
                name = name.Replace(invalid, '_');
            }
            return name;
        }

        internal static bool TryGetProbe(DeviceHostClient client, out string probeKey, out string connectArgs)
        {
            probeKey = null;
            connectArgs = null;
            var host = client?.Host;
            if (host == null)
            {
                return false;
            }
            if (IPAddress.TryParse(host.SName, out _) || host.SType == InterfaceTypes.TCP && !string.IsNullOrEmpty(host.SName))
            {
                probeKey = host.SName;
                connectArgs = $"rtt connect --ip {host.SName} --noreset --timestamp --force";
                return true;
            }
            if (!string.IsNullOrEmpty(host.JName))
            {
                probeKey = host.JName;
                connectArgs = $"rtt connect -s {host.JName} --noreset --timestamp --force";
                return true;
            }
            return false;
        }

        private sealed class RttSession
        {
            private readonly string _commanderPath;
            private readonly string _probeKey;
            private readonly string _connectArgs;
            private readonly string _logPath;
            private readonly Action<bool, string> _logAction;
            private readonly object _fileLock = new object();
            private readonly object _processLock = new object();
            private volatile bool _stop;
            private Process _process;
            private Thread _worker;

            public RttSession(string commanderPath, string probeKey, string connectArgs, string logPath, Action<bool, string> logAction)
            {
                _commanderPath = commanderPath;
                _probeKey = probeKey;
                _connectArgs = connectArgs;
                _logPath = logPath;
                _logAction = logAction;
            }

            public void Start()
            {
                if (_worker != null && _worker.IsAlive)
                {
                    return;
                }
                _stop = false;
                _worker = new Thread(Run) { IsBackground = true, Name = "rtt-" + _probeKey };
                _worker.Start();
            }

            public void Stop()
            {
                _stop = true;
                KillProcess();
                var worker = _worker;
                if (worker != null && worker.IsAlive)
                {
                    worker.Join(5000);
                }
            }

            private void Run()
            {
                int quickFailures = 0;
                Append("--- RTT start ---");
                while (!_stop)
                {
                    var started = DateTime.UtcNow;
                    var process = TryStartProcess();
                    if (process == null)
                    {
                        if (_stop)
                        {
                            continue;
                        }
                        quickFailures++;
                        if (quickFailures > MaxQuickFailures)
                        {
                            Append("--- RTT stopped after repeated connect failures ---");
                            _logAction(false, $"RTT connect failed for {_probeKey}");
                            break;
                        }
                        Thread.Sleep(ReconnectDelayMs);
                        continue;
                    }

                    process.WaitForExit();
                    var uptimeMs = (DateTime.UtcNow - started).TotalMilliseconds;
                    KillProcess();

                    if (_stop)
                    {
                        break;
                    }

                    Append("--- RTT reconnect ---");
                    quickFailures = uptimeMs < QuickFailureThresholdMs ? quickFailures + 1 : 0;
                    if (quickFailures > MaxQuickFailures)
                    {
                        Append("--- RTT stopped after repeated connect failures ---");
                        _logAction(false, $"RTT session for {_probeKey} exited repeatedly");
                        break;
                    }
                    Thread.Sleep(ReconnectDelayMs);
                }
                Append("--- RTT stop ---");
            }

            private Process TryStartProcess()
            {
                try
                {
                    var process = new Process();
                    process.StartInfo.FileName = _commanderPath;
                    process.StartInfo.Arguments = _connectArgs;
                    process.StartInfo.UseShellExecute = false;
                    process.StartInfo.RedirectStandardOutput = true;
                    process.StartInfo.RedirectStandardError = true;
                    process.StartInfo.CreateNoWindow = true;
                    process.OutputDataReceived += OnOutput;
                    process.ErrorDataReceived += OnOutput;
                    if (!process.Start())
                    {
                        _logAction(false, $"RTT process did not start for {_probeKey}");
                        return null;
                    }
                    process.BeginOutputReadLine();
                    process.BeginErrorReadLine();
                    lock (_processLock)
                    {
                        if (_stop)
                        {
                            KillTree(process);
                            process.Dispose();
                            return null;
                        }
                        _process = process;
                    }
                    return process;
                }
                catch (Exception ex)
                {
                    _logAction(false, $"RTT connect {_probeKey}: {ex.Message}");
                    return null;
                }
            }

            private void OnOutput(object sender, DataReceivedEventArgs e)
            {
                if (!string.IsNullOrEmpty(e.Data))
                {
                    Append(e.Data);
                }
            }

            private void Append(string line)
            {
                try
                {
                    lock (_fileLock)
                    {
                        File.AppendAllText(_logPath, $"{DateTime.Now:HH:mm:ss.fff} {line}{Environment.NewLine}");
                    }
                }
                catch (Exception ex)
                {
                    _logAction(false, $"RTT log write {_probeKey}: {ex.Message}");
                }
            }

            private void KillProcess()
            {
                Process process;
                lock (_processLock)
                {
                    process = _process;
                    _process = null;
                }
                if (process == null)
                {
                    return;
                }
                try
                {
                    KillTree(process);
                }
                catch (Exception ex)
                {
                    _logAction(false, $"RTT stop {_probeKey}: {ex.Message}");
                }
                finally
                {
                    process.Dispose();
                }
            }

            /// <summary>
            /// commander.exe launches simplicity_commander, and that child holds the adapter lock.
            /// Killing only the parent leaves the lock in place for the next commander call.
            /// </summary>
            private static void KillTree(Process process)
            {
                try
                {
                    if (process.HasExited)
                    {
                        return;
                    }
                }
                catch (InvalidOperationException)
                {
                    return;
                }

#if NETFRAMEWORK
                using (var killer = new Process())
                {
                    killer.StartInfo.FileName = "taskkill.exe";
                    killer.StartInfo.Arguments = "/PID " + process.Id + " /T /F";
                    killer.StartInfo.CreateNoWindow = true;
                    killer.StartInfo.UseShellExecute = false;
                    if (killer.Start())
                    {
                        killer.WaitForExit(3000);
                    }
                }
#else
                process.Kill(entireProcessTree: true);
#endif
                try
                {
                    process.WaitForExit(3000);
                }
                catch (InvalidOperationException)
                {
                }
            }
        }
    }
}
