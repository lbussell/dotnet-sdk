---
name: reproduce-sdk-issue
description: Reproduce a .NET SDK GitHub issue with a minimal project and produce a binary log (binlog). Use when an SDK issue report has no binlog, or to verify that a reported problem reproduces.
---

Read the issue (default repo dotnet/sdk). Use an attached binlog or repro project if there
is one; otherwise build the smallest project that has only the reported properties and
packages, matching the reported SDK version, TFM, command (`publish` vs `build`), and
multi-project structure. Run the reported command with `/bl:1.binlog` and confirm the
symptom in the output.

If it does not reproduce, report the configurations, commands, and observations, and
possible reasons, then stop: do not analyze an unconfirmed repro.

Report the binlog path, the command that produced it, and whether the symptom was
confirmed. Keep a from-scratch repro project next to the binlog.
