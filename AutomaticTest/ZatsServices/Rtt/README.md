
<!--
SPDX-License-Identifier: BSD-3-Clause
SPDX-FileCopyrightText: Silicon Laboratories Inc. <https://www.silabs.com>
SPDX-FileCopyrightText: Z-Wave Alliance <https://z-wavealliance.org>
-->

# RTT debug logs

Task: [SQA_ZWAVE-3493] — Add RTT support for ZATS.

Goal: save debug logs from each connected device through the RTT interface into that test case's log folder.

## Enable

Capture is off unless the console is started with `-rtt` or `--rttEnable`.

`commander.exe` must be on the profile (`CommanderAppPath`). If it is missing, capture is skipped and the test run continues.

## Output

One file per device, written into the test-case report folder:

```text
{TestCaseLogName}_{probe}_{alias}.rtt.log
```

`TestCaseLogName` is the same unique name used for other per-test-case logs (including `-2`, `-3`, … on reruns / `NumberOfRuns`). `alias` is the device alias, or `device` when the alias is empty. `probe` is the J-Link serial (`JName`) or the probe IP (`SName` for a TCP host).

Each file is the Simplicity Commander RTT console (`rtt connect`) with Commander `--timestamp` lines. The session uses `--noreset` and `--force`. A dropped session reconnects. After repeated quick failures the file records that capture stopped.

## Commander

RTT holds the debug adapter. Before a Commander command, capture stops for the probe named in that command (`--serialno`, `-s`, or `--ip`) and starts again when the command finishes. Other devices keep logging.

Device reset (`ResetSample`) and adapter reset (`BoardHardReset`) also go through Commander, so RTT is paused for that probe until the command returns and `rtt connect` reattaches. Startup / boot output right after a reset during a test is therefore not captured.