# Public Git history and builds

Development continues on `main` in [MuXue1230-owo/NexaCL-Plugin-Sidecar](https://github.com/MuXue1230-owo/NexaCL-Plugin-Sidecar).
Clone it with a Git client that supports SHA-256 repositories.

The [commit map](plugin-commits.tsv) pairs the 72 commits on the original
`Nexa-MC/PluginSidecar` main line through `13b655a0cc50f59c2e21a723dac5ea5c15d231c4`
with their SHA-256 counterparts through `6e7de3c2f91e059324b2d6bcc680e0e7c5b328bce142749fb602478cc6715f24`.
All 15,428 file snapshots were checked by name, mode and content, together
with parent order, author, committer, dates and messages. The three original
signatures can be verified against the SHA-1 objects in the original
repository. The new history excludes unrelated branch heads, release tags
and release assets.

## Host contract

The Worker version stays at `0.2.0-alpha.14`. Its package contract stays at
`0.1.0-alpha.23` from [the pinned NexaCL tree](https://github.com/MuXue1230-owo/NexaCL/commit/0eb085dd28fe1a7bf43c35e0349d103b2b73915d914f32a8cf0a4cd2b4413fdc).
The package preparation command fetches that one commit into a separate
cache and verifies its tree. It also accepts `--source /path/to/NexaCL`
for a local SHA-256 clone containing the same object.

The launcher checks out this public repository at the full revision in its
`eng/release/plugin-sidecar-source.lock.json` and compiles the native Worker.
Its source build needs no personal access token or prebuilt Worker release.
Source Link retains the complete commit ID. See [local build and verification](../README.md#build-and-validate).
