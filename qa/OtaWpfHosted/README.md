# Hosted Windows OTA for the actual WPF application

Run the manually dispatched workflow on GitHub-hosted Windows with .NET SDK 10.0.203. Its QA step is:

    ./qa/OtaWpfHosted/Run-Hosted.ps1

Do not run this script on a user's PC or any self-hosted runner. Neither the workflow
nor the program should upload the fixture executables, ZIP, manifests, receipts, output
folders, or signing key. Production release packaging does not use this script or build property.

The test builds two Windows x64 self-contained, single-file PulseDeck WPF app executables
from the same reviewed checkout, with actual informational versions 0.1.0-alpha.9 and
0.1.0-alpha.10. This does not claim that a previously distributed alpha.9 executable
already contains the finished updater. A P-256 key is created in the harness process,
never exported privately. The separate test-only app variant compiles only that key's
public SPKI. A fixed in-process HTTP handler serves three local release fixture files;
no GitHub feed, localhost HTTP server, production signature, or production configuration
is used. The required tosu paths are inert text markers, deliberately not an executable.
An embedded Engine is not present and no game, hardware, BLE or device service is started.

The actual alpha.9 WPF update button handler runs through the signed download/stager,
WPF shutdown path and native authenticated waiter. The real alpha.10 app establishes
the private readiness exchange, acquires the usual singleton and renders the real
window with zero opacity before confirming. Only hosted fixture processes self-exit
to finish these tests. The production path has no test flags or markers.

| Case | Expected observation |
| --- | --- |
| valid | Alpha.9 exits cleanly and an actual distinct alpha.10 process completes private render readiness; exact staged ZIP, metadata, signature and candidate EXE match independently checked bytes. |
| bad-signature | Normal preparation rejects a changed signature before placing any candidate or starting its waiter. |
| bad-archive | Correctly signed metadata with a same-size, changed ZIP is rejected; no candidate or waiter starts. |
| no-ready | Actual alpha.10 renders but deliberately withholds readiness; the real waiter refuses completion with no automatic fallback. |
| blocked-floor | Actual alpha.10 renders, but a held private receipt commit lock prevents the waiter from acknowledging acceptance. |

Only valid handoff may create the exact publisher-signed acceptance receipt. Every
failure must leave it absent. Each failure also verifies the old installed fixture bytes are unchanged and then explicitly
launches the retained alpha.9 in a second real WPF render test. That recovery launch is a
tester action, not an automatic binary rollback. The fixture uses a fresh runner-only root
and leaves cleanup to the hosted VM. These tests are evidence for the restart chain only;
they don't replace external production release signing, pinned feed/distribution
verification, a production readiness decision, or hardware checks.
