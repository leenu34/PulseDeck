# PulseDeck Alpha.9: hosted review candidate

This workflow generates a **review-only** Actions ZIP for the Alpha.9 bootstrap. It never writes to releases, the signed feed, or the user's PC. Publishing and signing are distinct owner steps.

## Inputs and sequence

1. Finish the [embedded Engine license review](intiface-license-audit.md) for a successful official Windows locked build with `license_evidence=true`. Inspect the reviewed EXE and the license evidence independently. Put the **actually reviewed** UTF-8 notice text at `tools/release-data/intiface/THIRD-PARTY-NOTICES.txt` in the exact source commit to be packaged; never put a placeholder there. Compute its SHA-256 after review. The collection output is evidence, not permission to redistribute or final notices.
2. On the exact reviewed checkout, dispatch `Hosted PulseDeck Alpha.9 package candidate`. Values:
   - `expected_commit`: full PulseDeck commit SHA corresponding to the selected workflow run branch/ref.
   - `engine_run_id`: numeric ID of the above successful official Engine build, both artifacts still retained.
   - `engine_sha256`: approved SHA-256 of that run's PulseDeck-IntifaceEngine.exe.
   - `license_evidence_sha256`: approved SHA-256 of that same run's license-evidence/review.json.
   - `notices_sha256`: approved SHA-256 of the completed notice text in the reviewed checkout.
   - `enable_release_ota`: default false. True only after the [OTA rollout gates](ota-alpha9-rollout.md) are met. An OTA-enabled package is still a review candidate, not an instruction to switch the feed.
3. Review the Actions artifact's exact ZIP, payload.csv and candidate-review.json independently. The packer previews both staged and extracted builds, revalidates the embedded seal in the final ZIP, and runs the same archive-layout parser used by the signing tool. Test/debug executables, unsigned scratch manifests and credentials are excluded from the artifact. Use the reviewed ZIP bytes unchanged if approved; do not rebuild or reuse an earlier ZIP as equivalent.
4. Proceed with the [separate release/signing plan](ota-alpha9-rollout.md) only after all technical and notice review gates pass. A green build doesn't certify physical Bluetooth compatibility or advance the signed update channel.

## Network and boundaries

The only pre-existing payload input is the [official Alpha.8 release ZIP](https://github.com/leenu34/PulseDeck/releases/tag/v0.1.0-alpha.8): 111537846 bytes and SHA-256 `A8F7130070D20230C71EBB14F3DD3C231C3C74AB95529FBB46A7E26C05393D74`. Pack additionally verifies its individual pinned tosu/licensing files. Dependencies are restored from the official NuGet service via the [NuGet restore command](https://learn.microsoft.com/en-us/dotnet/core/tools/dotnet-restore) to runner scratch with fixed .NET 10.0.203 SDK and 10.0.7 runtime packs; Pack's actual restore is offline. The Actions read token is present only while [importing the two named review artifacts](https://cli.github.com/manual/gh_run_download), not while validating, compiling or packing. No key, token, active config, game, device, CI fixture, or embedded Engine probe is included.
