"""Collect REVIEW-ONLY licensing evidence for the pinned hosted Intiface build.

No subprocesses, network, extraction of executable payloads, or publication.
Run only after the locked release build and PE import check, on its own runner.
The output is deliberately not THIRD-PARTY-NOTICES.txt or a release input.
"""
from __future__ import annotations

import hashlib
import json
import os
import re
import stat
import sys
import tarfile
import tomllib
from pathlib import Path, PurePosixPath

MIB = 1024 * 1024
TARGET = "x86_64-pc-windows-gnullvm"
REGISTRY = "registry+https://github.com/rust-lang/crates.io-index"
FORK = {
    "schema": 1,
    "upstream": "6d879ff831bcf175249c094ff7ada76b1dee7bc2",
    "patchSha256": "05f1ca97f607a0d5e91cb069798f5bc2a30b923aa2352cc2e780ac61f667f06f",
    "rustCommit": "d080e7dff1b0fc54541545252818f8cccf995d05",
    "target": TARGET,
    "lockSha256": "eb6915b8e3694dd239e2e98279b273e37fbbc74a7b7f14eb8f4c3f360624b2bd",
}
TOKEN = r"[A-Za-z0-9][A-Za-z0-9_.+-]{0,100}"
PACKAGE_LINE = re.compile(rf"^({TOKEN}) v({TOKEN})(?:\s|$)")
HEX = re.compile(r"[a-f0-9]{64}\Z")
LICENSE_NAME = re.compile(
    r"^(?:licen[cs]es?|notices?|copyright|copying|unlicense|"
    r"third[ ._-]*party|authors|patents|legal|credits)(?:[ ._-]|$)",
    re.I,
)
SDL = re.compile(r"^(?:buttplug_server_hwmgr_sdl_gamepad|sdl3(?:[-_].*)?)$", re.I)
DLL = re.compile(r"^\s*([A-Za-z0-9_.-]+\.dll)\s*$", re.I | re.M)
NATIVE = {".lib", ".a", ".o", ".obj", ".dll"}


def need(ok: bool, reason: str) -> None:
    if not ok:
        raise ValueError(reason)


def enum_token(value: str) -> str:
    need(isinstance(value, str) and re.fullmatch(TOKEN, value) is not None, "invalid audit token")
    return value


def ordinary(path: Path, directory: bool, maximum: int = 0) -> Path:
    need(path.is_absolute() and not str(path).startswith("\\\\"), "local absolute audit path required")
    need(path == Path(os.path.abspath(path)), "non-canonical audit path")
    for entry in (path, *path.parents):
        info = entry.lstat()
        need(not (info.st_file_attributes & stat.FILE_ATTRIBUTE_REPARSE_POINT), "linked audit input")
        if entry != path or directory:
            need(stat.S_ISDIR(info.st_mode), "non-directory audit parent")
        else:
            need(stat.S_ISREG(info.st_mode) and 0 < info.st_size <= maximum, "invalid audit file length/type")
    return path


def require_inside(base: Path, child: Path) -> Path:
    need(child != base and child.is_relative_to(base), "audit input outside its designated root")
    return child


def read(path: Path, maximum: int) -> bytes:
    return ordinary(path, False, maximum).read_bytes()


def sha(path: Path, maximum: int) -> str:
    with ordinary(path, False, maximum).open("rb") as file:
        return hashlib.file_digest(file, "sha256").hexdigest()


def json_bytes(value: object) -> bytes:
    return (json.dumps(value, ensure_ascii=True, indent=2, sort_keys=True) + "\n").encode()


def parse_package(blob: bytes, inherited: dict | None = None) -> tuple[tuple[str, str], str | None, str | None]:
    fields = tomllib.loads(blob.decode("utf-8"))["package"]

    def get(key: str):
        value = fields.get(key)
        if isinstance(value, dict) and value.get("workspace") is True and inherited is not None:
            value = inherited.get(key)
        need(value is None or isinstance(value, str), "Unexpected Cargo package field")
        return value

    return (enum_token(get("name")), enum_token(get("version"))), get("license"), get("license-file")


def license_name(part: PurePosixPath) -> bool:
    return LICENSE_NAME.search(part.name) is not None or any(
        p.lower() in {"license", "licenses", "licences", "notices"} for p in part.parts[:-1]
    )


def safe_relative(text: str) -> PurePosixPath:
    need("\\" not in text and ":" not in text and all(c.isprintable() for c in text), "unsafe archive path")
    path = PurePosixPath(text)
    need(not path.is_absolute() and 0 < len(path.parts) <= 64 and
         path.parts[0] not in {".", ".."} and ".." not in path.parts, "unsafe archive path")
    return path


class Evidence:
    def __init__(self) -> None:
        self.texts: dict[str, bytes] = {}
        self.total = 0

    def text(self, original: str, data: bytes) -> dict:
        need(0 < len(data) <= MIB, "invalid license evidence size")
        key = hashlib.sha256(data).hexdigest()
        if key not in self.texts:
            self.total += len(data)
            need(self.total <= 64 * MIB, "total license evidence exceeded cap")
            self.texts[key] = data
        # Extensions and paths in crate notices have no execution authority here.
        return {"sourceRelativePath": original, "sha256": key, "evidenceBlob": f"texts/{key}.txt"}


def inspect_crate(cache: Path, checksum: str, key: tuple[str, str], evidence: Evidence) -> dict:
    name, version = key
    root = f"{name}-{version}"
    blob = cache / f"{root}.crate"
    need(HEX.fullmatch(checksum) is not None and sha(blob, 64 * MIB) == checksum,
         "cached crate does not match Cargo.lock checksum")
    with tarfile.open(blob, mode="r:gz") as archive:
        manifest = None
        members: dict[PurePosixPath, tarfile.TarInfo] = {}
        total = 0
        for index, member in enumerate(archive):
            need(index < 40_000, "crate has too many archive entries")
            path = safe_relative(member.name)
            need(path.parts[0] == root, "crate archive root mismatch")
            total += member.size
            need(0 <= member.size <= 256 * MIB and total <= 384 * MIB, "crate expanded size exceeded cap")
            if len(path.parts) < 2:
                continue
            relative = PurePosixPath(*path.parts[1:])
            if member.isreg():
                need(relative not in members, "duplicate crate archive member")
                members[relative] = member
            if relative == PurePosixPath("Cargo.toml") and member.isreg():
                manifest = member
        need(manifest is not None and 0 < manifest.size <= MIB, "crate manifest absent")
        with archive.extractfile(manifest) as stream:
            observed, license_id, declared = parse_package(stream.read(MIB + 1))
        need(observed == key, "crate identity differs from build/lock")
        extra = safe_relative(declared) if declared else None
        selected = set(p for p in members if license_name(p))
        if extra is not None and extra in members:
            selected.add(extra)
        found = []
        # Read from verified .crate bytes, not modified unpacked cache content.
        for path in sorted(selected, key=lambda p: members[p].offset):
            member = members[path]
            if member.size == 0:
                continue
            need(member.size <= MIB, "crate license file exceeds cap")
            with archive.extractfile(member) as stream:
                found.append(evidence.text(path.as_posix(), stream.read(MIB + 1)))
    return {"source": "crates.io", "crateSha256": checksum, "licenseExpression": license_id,
            "declaredLicenseFile": declared, "declaredFileFound": extra is None or extra in members,
            "evidence": found}


def workspace_info(source: Path, package: Path, inherited: dict, evidence: Evidence,
                   exact_key: tuple[str, str]) -> dict:
    key, license_id, declared = parse_package(read(package, MIB), inherited)
    need(key == exact_key, "workspace package identity changed")
    root = package.parent
    files: set[Path] = set()
    for folder in {source, root}:
        for path in ordinary(folder, True).iterdir():
            if path.is_file() and license_name(PurePosixPath(path.name)):
                files.add(path)
    wanted = None
    if declared:
        inherited_file = isinstance(tomllib.loads(read(package, MIB).decode("utf-8"))["package"].get("license-file"), dict)
        wanted = Path(os.path.abspath((source if inherited_file else root) / declared))
        require_inside(source, wanted)
        if wanted.is_file():
            files.add(wanted)
    found = [evidence.text(path.relative_to(source).as_posix(), read(path, MIB))
             for path in sorted(files)]
    return {"source": "pinned upstream workspace", "upstreamCommit": FORK["upstream"],
            "licenseExpression": license_id, "declaredLicenseFile": (
                wanted.relative_to(source).as_posix() if wanted else None
            ), "declaredFileFound": wanted is None or wanted in files, "evidence": found}


def normal_graph(path: Path) -> set[tuple[str, str]]:
    result = set()
    for text in read(path, 8 * MIB).decode("utf-8-sig").splitlines():
        if not text.strip():
            continue
        match = PACKAGE_LINE.match(text)
        need(match is not None, "unexpected normalized runtime graph row")
        result.add((match[1], match[2]))
    need(("intiface-engine", "5.0.4") in result and len(result) <= 512, "empty or unbounded runtime graph")
    return result


def gather_messages(path: Path, build_exe: Path) -> tuple[dict, list]:
    units: dict[str, dict] = {}
    native = []
    finish = 0
    main = 0
    for line in read(path, 64 * MIB).decode("utf-8-sig").splitlines():
        if not line.startswith("{"):
            continue
        row = json.loads(line)
        reason = row.get("reason")
        if reason == "build-finished":
            need(row.get("success") is True, "Cargo release did not succeed")
            finish += 1
        if reason == "build-script-executed":
            native.append(row)
        if reason != "compiler-artifact":
            continue
        need(row.get("profile", {}).get("test") is False, "test artifacts forbidden in release evidence")
        package = row["package_id"]
        info = units.setdefault(package, {"manifest": Path(row["manifest_path"]), "kinds": set(), "features": set()})
        need(info["manifest"] == Path(row["manifest_path"]), "ambiguous Cargo package ID")
        info["kinds"].update(enum_token(k) for k in row["target"]["kind"])
        # Features can include dependency/feature syntax. Never expose raw env or Cargo command output.
        info["features"].update(x for x in row["features"] if re.fullmatch(r"[A-Za-z0-9+_./-]{1,120}", x))
        if row.get("executable") and Path(row["executable"]) == build_exe:
            main += 1
    need(main == 1 and finish == 1 and 1 <= len(units) <= 768 and len(native) <= 768,
         "did not capture one complete build of the exact Engine")
    return units, native


def native_items(target: Path, row: dict, identity: tuple[str, str]) -> dict:
    # Scoped to this runner's Cargo build outputs; raw paths and .env never exported.
    direct = [Path(row["out_dir"])]
    libs = []
    opaque = 0
    for label in row.get("linked_libs", []):
        if re.fullmatch(r"[A-Za-z0-9_:.,+=-]{1,160}", label):
            libs.append(label)
        else:
            opaque += 1
    outside = 0
    for label in row.get("linked_paths", []):
        direct.append(Path(label.split("=", 1)[-1]))
    local_dirs = set()
    for directory in direct:
        if not directory.is_absolute() or not directory.is_relative_to(target):
            outside += 1
            continue
        if directory.is_dir():
            local_dirs.add(ordinary(directory, True))
        else:
            outside += 1
    items = {}
    for directory in sorted(local_dirs):
        for path in directory.iterdir():
            if path.suffix.casefold() not in NATIVE:
                continue
            need(len(items) < 1024, "native inventory exceeded cap")
            relative = require_inside(target, path).relative_to(target).as_posix()
            items[relative] = sha(path, 128 * MIB)
    return {"package": identity, "buildScriptLinkedLibs": sorted(set(libs)),
            "unclassifiedLinkNames": opaque, "uninspectedLinkPaths": outside,
            "nativeFilesUnderCargoTarget": items}


def main() -> None:
    gates = {"GITHUB_ACTIONS": "true", "RUNNER_ENVIRONMENT": "github-hosted",
             "RUNNER_OS": "Windows", "RUNNER_ARCH": "X64", "GITHUB_EVENT_NAME": "push", "GITHUB_REF": "refs/heads/check/intiface-gnullvm-license2"}
    need(sys.platform == "win32" and all(os.getenv(k) == v for k, v in gates.items()),
         "named QA branch on hosted Windows x64 only")
    need(len(sys.argv) == 1, "fixed hosted job paths only")
    root = ordinary(Path(os.environ["GITHUB_WORKSPACE"]), True)
    runner = ordinary(Path(os.environ["RUNNER_TEMP"]), True)
    source = ordinary(root / "engine-ci-work" / "upstream", True)
    target = ordinary(runner / "intiface-gnullvm-target", True)
    cargo = ordinary(runner / "intiface-gnullvm-cargo", True)
    review = ordinary(root / "engine-ci-output" / "review", True)
    candidate = ordinary(root / "engine-ci-output" / "locked-candidate", True)
    audited = root / "engine" / "embedded" / "rust-fork"
    need(json.loads(read(audited / "approved-lock" / "provenance.json", MIB)) == {**FORK, "target": "x86_64-pc-windows-msvc"},
         "unexpected approved dependency provenance")
    need(sha(audited / "pulsedeck-auth-stdin-v1.patch", MIB) == FORK["patchSha256"], "unexpected fork patch")
    lock_path = source / "Cargo.lock"
    need(sha(lock_path, 2 * MIB) == FORK["lockSha256"] and
         sha(audited / "approved-lock" / "Cargo.lock", 2 * MIB) == FORK["lockSha256"], "unreviewed Cargo.lock")
    locked = {}
    for p in tomllib.loads(read(lock_path, 2 * MIB).decode("utf-8"))["package"]:
        key = (p["name"], p["version"])
        need(key not in locked and p.get("source") in {None, REGISTRY}, "unexpected dependency source")
        locked[key] = p

    exe = target / TARGET / "release" / "intiface-engine.exe"
    packed = candidate / "PulseDeck-IntifaceEngine.exe"
    desc = json.loads(read(candidate / "candidate.json", MIB))
    digest = sha(exe, 64 * MIB)
    need(desc.get("role") == "non-promoted-ci-candidate" and desc.get("source") == FORK and
         desc.get("version") == "5.0.4" and desc.get("authAbi") == "pulsedeck-auth-stdin-v1" and
         desc.get("hardwareFreeOnly") is True and desc.get("redistributionNotApproved") is True and
         desc.get("sha256") == digest and sha(packed, 64 * MIB) == digest and
         desc.get("bytes") == exe.stat().st_size, "locked candidate bytes/provenance do not match")
    license_bytes = read(source / "LICENSE", 65536)
    need(hashlib.sha256(license_bytes.replace(b"\r\n", b"\n")).hexdigest() ==
         "414538a0c5426b40a2bcdba36f7d0fb75c8eb37acd2697d744e3b78a74b4758e" and
         license_bytes == read(candidate / "LICENSE-Buttplug.txt", 65536),
         "candidate upstream license differs from the pinned source")
    run_proof = read(review / "run-inputs.txt", MIB).decode("utf-8-sig").splitlines()
    commit = os.environ["GITHUB_SHA"]
    need(re.fullmatch(r"[a-f0-9]{40}", commit) is not None and
         {"mode=locked", f"pulse_deck_commit={commit}", f"upstream_commit={FORK['upstream']}",
          f"patch_sha256={FORK['patchSha256']}", f"rust_commit={FORK['rustCommit']}",
          f"rust_target={TARGET}", "rustflags=link-self-contained=no"}.issubset(run_proof),
         "build run evidence differs from the locked input")
    compiler = read(review / "compiler.txt", MIB).decode("utf-8-sig").splitlines()
    need({f"commit-hash: {FORK['rustCommit']}", "host: x86_64-pc-windows-msvc"}.issubset(compiler),
         "compiler evidence differs from the approved toolchain")
    normal = normal_graph(runner / "pulsedeck-release-normal.txt")
    units, build_scripts = gather_messages(runner / "pulsedeck-release-build.jsonl", exe)

    evidence = Evidence()
    inherited = tomllib.loads(read(source / "Cargo.toml", MIB).decode("utf-8"))["workspace"].get("package", {})
    results = {}
    ids = {}
    for package_id, unit in units.items():
        path = ordinary(unit["manifest"], False, MIB)
        need(path.name == "Cargo.toml", "unexpected artifact manifest name")
        key, _, _ = parse_package(read(path, MIB), inherited if path.is_relative_to(source) else None)
        need(key in locked and key not in results and not SDL.match(key[0]), "invalid compiled graph package")
        package = locked[key]
        if path.is_relative_to(source):
            need(package.get("source") is None and package_id.startswith("path+file:"),
                 "unreviewed workspace dependency")
            tracked = workspace_info(source, path, inherited, evidence, key)
        else:
            relative = require_inside(cargo / "registry" / "src", path).relative_to(cargo / "registry" / "src")
            need(len(relative.parts) == 3 and relative.parts[1] == f"{key[0]}-{key[1]}" and
                 package.get("source") == REGISTRY and package_id.startswith(REGISTRY + "#"),
                 "unreviewed or ambiguous registry dependency")
            cache = ordinary(cargo / "registry" / "cache" / enum_token(relative.parts[0]), True)
            tracked = inspect_crate(cache, package.get("checksum", ""), key, evidence)
        tracked.update({"name": key[0], "version": key[1],
                        "compiledTargetKinds": sorted(unit["kinds"]), "featuresObserved": sorted(unit["features"]),
                        "normalRuntimeGraph": key in normal})
        results[key] = tracked
        ids[package_id] = key
    need(normal.issubset(results), "runtime graph differs from actual build; compare release flags before review")

    imports = sorted({match.lower() for match in DLL.findall(
        read(review / "windows-dependents.txt", MIB).decode("utf-8-sig"))})
    need(bool(imports) and not any(re.match(r"^(?:vcruntime\d|msvcp\d|concrt\d|sdl3)", s) for s in imports),
         "missing PE imports or unexpected external redistributable")
    need(all(row["package_id"] in ids for row in build_scripts), "orphan native build-script record")
    native = [native_items(target, row, ids[row["package_id"]]) for row in build_scripts]
    output = review / "license-evidence"
    output.mkdir()
    (output / "texts").mkdir()
    for digest, blob in evidence.texts.items():
        with (output / "texts" / f"{digest}.txt").open("xb") as file:
            file.write(blob)
    report = {"schema": 1, "role": "review-only", "redistributionApproved": False,
              "hostedRunId": enum_token(os.environ["GITHUB_RUN_ID"]), "checkoutCommit": commit, "fork": FORK,
              "engineSha256": desc["sha256"], "engineBytes": desc["bytes"],
              "items": [results[key] for key in sorted(results)], "peImports": imports,
              "nativeLinks": native,
              "runtimeCratesWithoutPackagedText": [key for key in sorted(normal) if not results[key]["evidence"]],
              "runtimeCratesWithMissingDeclaredText": [key for key in sorted(normal)
                                                       if not results[key]["declaredFileFound"]],
              "requiresManualReview": ["SPDX alternatives and author/notice text", "proc-macro-generated code",
                                       "build-script native or bundled code and link arguments",
                                       "Rust stdlib and LLVM/MinGW static native implementation and import archives"]}
    (output / "review.json").write_bytes(json_bytes(report))
    print(f"Review only: {len(normal)} runtime graph entries, {len(results)} compiled packages, "
          f"{len(evidence.texts)} unique notice files. Not approved for redistribution.")


if __name__ == "__main__":
    try:
        main()
    except Exception as error:
        # Keep absolute CI paths and native diagnostics out of public logs.
        safe = str(error) if type(error) is ValueError else type(error).__name__
        print(f"Intiface license evidence blocked: {safe}", file=sys.stderr)
        raise SystemExit(1)
