# Hst Commander: feature roadmap ideas

Handoff from a Claude chat (31 December 2026). These are suggestions, not decisions.

Repo: https://github.com/henrikstengaard/hst-commander

## Audience

Both Amiga users and people wanting a general Total Commander alternative.

## Check first

The suggestions were based on a late-November 2026 copy of the README and some
December pull requests. `docs/status.md`, the full release list and the open
issues could not be read. Before planning, check those and the code, and mark
anything below that already exists or is planned.

## Suggested next release

1. SFTP private keys (README lists them as not implemented)
2. Background operation queue: pause, retry, error log. Build early, so sync,
   imaging and large copies can run on it.
3. Directory compare and sync across any two volumes, by date, size or contents.
   Allow for timestamp precision, name case and Amiga metadata differences.

## Core features, both audiences

- Multi-rename: placeholders, regex, counters, preview, undo, and the target
  volume's naming rules
- Tabs with saved sessions, including mounted images

## For Total Commander users

- Side-by-side file diff
- Customisable shortcuts, and a user command menu or button bar
- Flat "branch view" of all subdirectories
- Folder sizes in the pane
- Checksum create and verify
- Total Commander keymap preset

## For Amiga users

- RDB partition editing with preview before writing (README: RDB, MBR and GPT
  partition changes not implemented)
- Disk imaging with verify: disk to image and image to disk
- IFF/ILBM and MOD preview
- Hunk executable viewer and WHDLoad slave info
- Launch ADF/HDF images in WinUAE or FS-UAE

## Smaller gaps listed in the README

- Writing to Amiga images inside other images
- Shift+F4 to create a new file

## Design principle

Keep the core general. Put Amiga features in the existing Amiga plugin where
possible, and extend the plugin API where it falls short (custom viewers,
partition tools).
