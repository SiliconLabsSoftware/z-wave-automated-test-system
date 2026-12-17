// SPDX-License-Identifier: BSD-3-Clause
// SPDX-FileCopyrightText: Silicon Laboratories Inc. <https://www.silabs.com>
// SPDX-FileCopyrightText: Z-Wave Alliance <https://z-wavealliance.org>
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using System.Threading;
using Utils;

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
        private const int WorkerStopTimeoutMs = 10000;
        private const int ProcessExitTimeoutMs = 3000;

        private static readonly Regex ProbeArgument = new Regex(
            @"(?:--serialno|-s|--ip)\s+(\S+)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static RttLogManager _active;

        private readonly object _gate = new object();
        private readonly Dictionary<string, RttSession> _sessions =
            new Dictionary<string, RttSession>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, int> _pauseCounts =
            new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        private readonly Action<bool, string> _logAction;
        private readonly string _commanderPath;
        private string _logDirectory;
        private string _testCaseLogName;

        public RttLogManager(string commanderPath, Action<bool, string> logAction)
        {
            _commanderPath = commanderPath;
            _logAction = logAction ?? ((ok, message) => { });
        }

        public void Start(IEnumerable<DeviceHostClient> hosts, string logDirectory, string testCaseLogName)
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
            _testCaseLogName = testCaseLogName;
            var toStart = new List<RttSession>();
            lock (_gate)
            {
                _active = this;
                _pauseCounts.Clear();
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
                    string logPath = BuildLogPath(client.Host, probeKey);
                    var session = new RttSession(_commanderPath, probeKey, connectArgs, logPath, _logAction);
                    _sessions.Add(probeKey, session);
                    toStart.Add(session);
                }
            }
            foreach (var session in toStart)
            {
                bool ok = session.Start();
                _logAction(ok, ok
                    ? $"RTT capture started for {session.ProbeKey}: {session.LogPath}"
                    : $"RTT capture failed to start for {session.ProbeKey}");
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
                _pauseCounts.Clear();
            }
            bool ok = true;
            foreach (var session in sessions)
            {
                ok &= session.Stop();
            }
            if (sessions.Count > 0)
            {
                _logAction(ok, ok ? "RTT capture stopped" : "RTT capture stop incomplete");
            }
        }

        /// <summary>
        /// Pause RTT for probes named in a Commander command so that command can lock the adapter.
        /// Best-effort: always returns (null when nothing to pause). Stop failures are logged; caller still runs Commander.
        /// Dispose resumes only probes that were paused.
        /// </summary>
        public static IDisposable PauseForCommanderArgs(string args)
        {
            RttLogManager active = _active;
            if (active == null || string.IsNullOrEmpty(args))
            {
                return null;
            }

            var acquired = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (Match match in ProbeArgument.Matches(args))
            {
                string probeKey = match.Groups[1].Value;
                if (string.IsNullOrEmpty(probeKey) || !seen.Add(probeKey))
                {
                    continue;
                }
                if (active.PauseProbe(probeKey))
                {
                    acquired.Add(probeKey);
                }
            }

            return acquired.Count > 0 ? new PauseScope(active, acquired) : null;
        }

        private sealed class PauseScope : IDisposable
        {
            private readonly RttLogManager _manager;
            private readonly List<string> _probeKeys;
            private bool _disposed;

            public PauseScope(RttLogManager manager, List<string> probeKeys)
            {
                _manager = manager;
                _probeKeys = probeKeys;
            }

            public void Dispose()
            {
                if (_disposed)
                {
                    return;
                }
                _disposed = true;
                for (int i = _probeKeys.Count - 1; i >= 0; i--)
                {
                    _manager.ResumeProbe(_probeKeys[i]);
                }
            }
        }

        /// <summary>
        /// Acquire one pause on the probe. Returns true when this call owns a pause slot that must be resumed.
        /// Stop is best-effort: failure is logged, the pause is still held so Dispose can restart capture.
        /// </summary>
        private bool PauseProbe(string probeKey)
        {
            RttSession session;
            bool shouldStop;
            lock (_gate)
            {
                if (!_sessions.TryGetValue(probeKey, out session))
                {
                    return false;
                }
                int count;
                _pauseCounts.TryGetValue(probeKey, out count);
                _pauseCounts[probeKey] = ++count;
                shouldStop = count == 1;
            }

            if (!shouldStop)
            {
                return true;
            }

            if (session.Stop())
            {
                _logAction(true, $"RTT capture stopped for {probeKey}");
            }
            else
            {
                _logAction(false, $"RTT capture stop failed for {probeKey}; Commander will still run");
            }
            return true;
        }

        private void ResumeProbe(string probeKey)
        {
            if (string.IsNullOrEmpty(probeKey))
            {
                return;
            }
            RttSession session = null;
            bool shouldStart = false;
            lock (_gate)
            {
                int count;
                if (!_pauseCounts.TryGetValue(probeKey, out count) || count <= 0)
                {
                    return;
                }
                if (--count == 0)
                {
                    _pauseCounts.Remove(probeKey);
                    shouldStart = _sessions.TryGetValue(probeKey, out session);
                }
                else
                {
                    _pauseCounts[probeKey] = count;
                }
            }
            if (shouldStart)
            {
                bool ok = session.Start();
                _logAction(ok, ok
                    ? $"RTT capture started for {probeKey}"
                    : $"RTT capture failed to restart for {probeKey}");
            }
        }

        private string BuildLogPath(DeviceHost host, string probeKey)
        {
            string alias = string.IsNullOrEmpty(host.Alias) ? "device" : host.Alias;
            string fileName = SanitizeFileName($"{_testCaseLogName}_{probeKey}_{alias}.rtt.log");
            return Path.Combine(_logDirectory, fileName);
        }

        private static string SanitizeFileName(string name)
        {
            foreach (char invalid in Path.GetInvalidFileNameChars())
            {
                name = name.Replace(invalid, '_');
            }
            return name;
        }

        /// <summary>
        /// Same adapter as programming via <see cref="SimplicityCommanderCli.GetAdapterArgument"/>.
        /// IP -> --ip, otherwise --serialno with JName.
        /// </summary>
        internal static bool TryGetProbe(DeviceHostClient client, out string probeKey, out string connectArgs)
        {
            probeKey = null;
            connectArgs = null;
            var host = client?.Host;
            if (host == null)
            {
                return false;
            }

            string adapter = SimplicityCommanderCli.GetAdapterArgument(host.SName, host.JName);
            if (string.IsNullOrEmpty(adapter))
            {
                return false;
            }

            if (adapter.StartsWith("--ip ", StringComparison.OrdinalIgnoreCase))
            {
                probeKey = adapter.Substring(5);
            }
            else if (adapter.StartsWith("--serialno ", StringComparison.OrdinalIgnoreCase))
            {
                probeKey = adapter.Substring(11);
            }
            else
            {
                return false;
            }

            connectArgs = $"rtt connect {adapter} --noreset --timestamp --force";
            return true;
        }

        private sealed class RttSession
        {
            private readonly string _commanderPath;
            private readonly string _probeKey;
            private readonly string _connectArgs;
            private readonly string _logPath;
            private readonly Action<bool, string> _logAction;
            private readonly object _lock = new object();
            private readonly object _fileLock = new object();
            private volatile bool _stop;
            private Process _process;
            private Thread _worker;

            public string ProbeKey => _probeKey;
            public string LogPath => _logPath;

            public RttSession(string commanderPath, string probeKey, string connectArgs, string logPath,
                Action<bool, string> logAction)
            {
                _commanderPath = commanderPath;
                _probeKey = probeKey;
                _connectArgs = connectArgs;
                _logPath = logPath;
                _logAction = logAction;
            }

            public bool Start()
            {
                lock (_lock)
                {
                    if (_worker != null && _worker.IsAlive && !_stop)
                    {
                        return true;
                    }
                }
                if (!Stop())
                {
                    _logAction(false, $"RTT restart blocked for {_probeKey}: previous stop failed");
                    return false;
                }
                lock (_lock)
                {
                    _stop = false;
                    _worker = new Thread(Run) { IsBackground = true, Name = "rtt-" + _probeKey };
                    _worker.Start();
                    return true;
                }
            }

            /// <summary>
            /// Signals stop and kills the Commander tree. Does not dispose the Process handle;
            /// the worker releases it after WaitForExit returns.
            /// </summary>
            public bool Stop()
            {
                Thread worker;
                lock (_lock)
                {
                    if (_worker == null || !_worker.IsAlive)
                    {
                        _worker = null;
                        return true;
                    }
                    _stop = true;
                    KillCurrentUnlocked();
                    worker = _worker;
                }

                if (!worker.Join(WorkerStopTimeoutMs))
                {
                    lock (_lock)
                    {
                        KillCurrentUnlocked();
                    }
                    if (!worker.Join(ProcessExitTimeoutMs))
                    {
                        _logAction(false, $"RTT stop timed out for {_probeKey}");
                        return false;
                    }
                }

                lock (_lock)
                {
                    _worker = null;
                }
                return true;
            }

            private void Run()
            {
                try
                {
                    int quickFailures = 0;
                    Append("--- RTT start ---");
                    while (!_stop)
                    {
                        DateTime started = DateTime.UtcNow;
                        Process process = TryStartProcess();
                        if (process == null)
                        {
                            if (_stop)
                            {
                                continue;
                            }
                            if (++quickFailures > MaxQuickFailures)
                            {
                                Append("--- RTT stopped after repeated connect failures ---");
                                _logAction(false, $"RTT connect failed for {_probeKey}");
                                break;
                            }
                            Thread.Sleep(ReconnectDelayMs);
                            continue;
                        }

                        try
                        {
                            process.WaitForExit();
                        }
                        catch (Exception ex)
                        {
                            _logAction(false, $"RTT wait {_probeKey}: {ex.Message}");
                        }
                        finally
                        {
                            ReleaseProcess(process);
                        }

                        if (_stop)
                        {
                            break;
                        }

                        Append("--- RTT reconnect ---");
                        double uptimeMs = (DateTime.UtcNow - started).TotalMilliseconds;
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
                catch (Exception ex)
                {
                    _logAction(false, $"RTT worker {_probeKey}: {ex.Message}");
                }
            }

            private Process TryStartProcess()
            {
                Process process = null;
                try
                {
                    process = new Process();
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
                        process.Dispose();
                        return null;
                    }
                    process.BeginOutputReadLine();
                    process.BeginErrorReadLine();
                    lock (_lock)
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
                    if (process != null)
                    {
                        try { process.Dispose(); }
                        catch { }
                    }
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

            /// <summary>
            /// Kill only. Caller must not dispose while the worker may be in WaitForExit.
            /// </summary>
            private void KillCurrentUnlocked()
            {
                Process process = _process;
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
                    _logAction(false, $"RTT kill {_probeKey}: {ex.Message}");
                }
            }

            private void ReleaseProcess(Process process)
            {
                if (process == null)
                {
                    return;
                }
                lock (_lock)
                {
                    if (_process == process)
                    {
                        _process = null;
                    }
                }
                try
                {
                    if (!process.HasExited)
                    {
                        KillTree(process);
                    }
                }
                catch (InvalidOperationException)
                {
                }
                catch (Exception ex)
                {
                    _logAction(false, $"RTT release {_probeKey}: {ex.Message}");
                }
                try
                {
                    process.Dispose();
                }
                catch (Exception ex)
                {
                    _logAction(false, $"RTT process dispose {_probeKey}: {ex.Message}");
                }
            }

            /// <summary>
            /// Kill commander.exe and simplicity_commander child.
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

#if NETCOREAPP3_0_OR_GREATER
                process.Kill(entireProcessTree: true);
#else
                using (var killer = new Process())
                {
                    killer.StartInfo.FileName = "taskkill.exe";
                    killer.StartInfo.Arguments = "/PID " + process.Id + " /T /F";
                    killer.StartInfo.CreateNoWindow = true;
                    killer.StartInfo.UseShellExecute = false;
                    if (killer.Start())
                    {
                        killer.WaitForExit(ProcessExitTimeoutMs);
                    }
                }
#endif
                try
                {
                    process.WaitForExit(ProcessExitTimeoutMs);
                }
                catch (InvalidOperationException)
                {
                }
            }
        }
    }
}
