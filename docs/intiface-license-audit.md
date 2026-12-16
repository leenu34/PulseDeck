# Intiface Engine: evidence for license review

This is a release gate, not a license grant, a ready-to-ship notice file, or a request to run on Kirill’s PC. The collector reads evidence from the exact locked `x86_64-pc-windows-msvc` release build on a manually dispatched Windows GitHub-hosted runner. It does not download crates, run Cargo or the EXE, connect to Intiface or Bluetooth, sign, publish, or alter any release.

## What we know now

- [Locked validation run 49732527752](https://github.com/leenu34/PulseDeck/actions/runs/49732527752) supplies the Windows candidate/provenance, graph and no-BLE/ABI/linkage checks. It is not a license audit. Reuse its candidate for release only if the new reviewed evidence, compiled artifact checks and approved output all bind to exactly the same engine SHA-256. If a pinned rebuild produces different bytes, review and validate the new bytes rather than reusing the old approval.
- The reviewed patch is `05f1ca97f607a0d5e91cb069798f5bc2a30b923aa2352cc2e780ac61f667f06f`; the authoritative whole-workspace lock is `eb6915b8e3694dd239e2e98279b273e37fbbc74a7b7f14eb8f4c3f360624b2bd`. That lock can contain crates not in the Windows Engine build. SDL was removed from the reachable Engine graph; a package name in the full lock is not proof of inclusion or exclusion in another configuration. The earlier hosted test did not activate Bluetooth: that is not a claim that Bluetooth support is absent from the compiled Engine.
- The existing [Build-HostedWindows.ps1](../engine/embedded/rust-fork/Build-HostedWindows.ps1) captures PE imports, not which native components linked statically. Pin and review both.

## Hosted integration

Dispatch the existing Windows embedded Engine workflow with **mode=locked** and **license_evidence=true**. The switch is off by default and rejected in review mode. The locked job keeps its exact compiler/features/rustflags, PE and hardware-free checks. When requested it captures the release build’s Cargo JSON and the normal dependency tree via the existing Checked and WritePlain helpers, while the working directory is the pinned upstream tree. No output from tests or a second profile enters this stream:

~~~powershell
$releaseJson = @(Checked 'cargo' @(
    "+$toolchain",'build','--locked','--release','-p','intiface-engine',
    '--target',$target,'--message-format=json'
))
WritePlain (Join-Path $env:RUNNER_TEMP 'pulsedeck-release-build.jsonl') $releaseJson

$runtimeGraph = @(Checked 'cargo' @(
    "+$toolchain",'tree','--locked','--offline','--target',$target,
    '-p','intiface-engine','-e','normal,no-proc-macro','--prefix','none','--charset','ascii'
))
WritePlain (Join-Path $env:RUNNER_TEMP 'pulsedeck-release-normal.txt') $runtimeGraph
~~~

After the same job has produced the checked EXE, candidate descriptor, upstream LICENSE copy and windows-dependents.txt, it invokes Collect-IntifaceLicenseEvidence.py with its preinstalled Python 3.11+ in isolated mode, using the existing warmed Cargo cache. Raw Cargo JSON can contain full filesystem paths or build-script environment entries; both raw inputs remain in RUNNER_TEMP and are not uploaded.

The collector writes only a new `engine-ci-output/review/license-evidence` folder. It compares compiled package IDs and observed features against the runtime-requested graph; checks warmed registry `.crate` bytes against their official Cargo.lock checksums; and keeps authoritative license/notice bytes in hash-named review blobs without extracting crate archives. It reports package identities, normal-runtime edges as a package inventory, any missing license evidence, PE imports, native-link directives, and scoped hashes of available native build outputs. It does not output an EXE, package, logs with local paths, or THIRD-PARTY-NOTICES.txt. Keep evidence separate from the existing executable candidate. On a failure, resolve the evidence discrepancy rather than making the collector accept unverified inputs.

## Independent manual gate

1. **Reachable license texts.** Review every runtime item and any included native or generated content. Map each item to its exact name, version and verified source; confirm SPDX alternatives and full author/copyright/notice language. Include all required attributions in the final file. Package-manifest expressions are evidence, not substitutes for license texts. If a crate omits a required text, retrieve it from that package’s authoritative exact upstream revision or published source, record its digest and release provenance, then review. Do not copy generic templates or infer author information. Build-only/proc-macro dependencies are not automatically distributed, but review their generated or bundled output before excluding them.
2. **Native and toolchain code.** Cross-check build-script link messages, static libraries, actual link arguments, generated code and final PE imports. Review nested native components in included crates, even when their parent crate has its own license. If link evidence cannot classify a path or a static library, investigate the exact release build; PE imports alone cannot close this gap. Review the [pinned Rust source](https://github.com/rust-lang/rust/tree/d080e7dff1b0fc54541545252818f8cccf995d05) for actual Rust standard-library/compiler-runtime notices. Confirm the exact MSVC and Windows SDK components and their applicable terms with [Microsoft’s distribution documentation](https://learn.microsoft.com/en-us/cpp/windows/redistributing-visual-cpp-files). This checklist neither approves redistribution rights nor requests bundling Windows system DLLs.
3. **Provenance.** Use [Cargo build JSON](https://doc.rust-lang.org/cargo/reference/external-tools.html#json-messages) to corroborate compiler-artifact and build-script records against the [Cargo target/normal graph](https://doc.rust-lang.org/cargo/commands/cargo-tree.html). The tree is an inventory approximation, so review differences, host-vs-target build units, implicit link arguments and dependencies missed by automatic detection. Record a disposition and source evidence for each unresolved or excluded entry.
4. **Approve only exact final files.** Once reviewed, produce a UTF-8 THIRD-PARTY-NOTICES.txt covering exact included code, preserve the original upstream component LICENSE separately, and approve the notice SHA-256 out of band against the exact engine SHA-256 and locked source. Then use [Seal-IntifaceBundle.ps1](../tools/Seal-IntifaceBundle.ps1) and the [packaging procedure](embedded-intiface-build.md). Review-only evidence is not packaged into the product; a generated draft, partial attribution, missing required text, or unreviewed digest is a release blocker. If the required notices exceed the current size bound, review a policy change instead of truncating them.
