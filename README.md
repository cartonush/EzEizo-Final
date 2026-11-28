# EzEizo-Final

Windows edition of EzEizo, with separate technician and Metis applications and a shared Microsoft Access database. The existing EzEizo PWA is the source of the interface; its pages and images are embedded into the two EXEs at build time.

## Status

This branch is an implementation draft. It is **not a released replacement** for the Firebase app. Access integration, the technician/Metis workflows, user migration, and Windows UI need end-to-end verification before deployment. No live Firebase records are contained in this repository.

## Distribution

The Windows CI build packages exactly:

```text
Technician.exe
Metis.exe
data/EzEizo.accdb
```

Both EXEs read the same database. By default they resolve `data/EzEizo.accdb` next to the EXEs; `EZEIZO_DATA_PATH` can point them to a different shared file. The file must be writable, and Access may create a transient `.laccdb` lock file in the same directory while an application is open. The three-file constraint describes the package at rest, not these normal runtime files.

Each Windows client running an EXE requires the **64-bit Microsoft 365 Access Runtime** and **Microsoft Edge WebView2 Runtime** installed locally. Placing the database on a server or cloud drive does not install those components on client computers. Install Access Runtime with the same architecture as the EXEs. Do not open the same `.accdb` concurrently through an unreliable sync-folder replica; a shared drive must support Access file locking.

## Build

The GitHub Actions workflow `.github/workflows/windows-build.yml` publishes both self-contained .NET 10 single-file WinForms/WebView2 applications for win-x64, generates a blank `.accdb` with Jackcess, exercises the database through both EXEs, checks embedded pages, and verifies the package file list. Sources, build scripts and tests remain in the repository; only the three items above belong in the distribution.

## User migration

Only user profiles are intended to move from the Firebase edition. The project does not contain user exports, personal numbers, or credentials. Firebase does not expose users' original passwords for migration; users will need temporary local passwords. A controlled import and verification are still outstanding. Existing fault and key-load records are not imported.

## First manager sign-in

The distributed Access file starts with no accounts. On its first launch, open `Metis.exe` and sign in with the manager email configured for this installation. The first manager sign-in creates that manager profile in Access and hashes the password locally; it does not contact Firebase. Technician accounts can then be created from the manager app or imported from a Firebase role-profile JSON export. The bootstrap email is restricted to the configured manager account.
