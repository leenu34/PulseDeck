# PulseDeck

PulseDeck is a Windows launcher for game-driven haptics. The first alpha brings the existing osu!lazer (mania / standard) and CS2 profiles into one launcher. Device selection and manual arming remain inside each profile in this alpha. No game, actuator, or update is started automatically.

- app/: desktop launcher.
- profiles/: reviewed game catalog and trusted module definitions.
- engine/: shared haptics controller under development; not connected to the alpha launcher yet.
- updates/: signed update verification under development; OTA is not enabled in the alpha.
- qa/: offline checks and smoke tests.

To propose a game, open a pull request. Include its documented telemetry source, privacy and safety behavior, and simulator coverage. The catalog is not a script runner. A new game must include a reviewed, bundled adapter. Do not include game files, local paths, private credentials, user data, or production signing keys.

Portable ZIPs belong in GitHub Releases. Leave Windows protections enabled; do not run files from unverified sources.