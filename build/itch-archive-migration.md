# itch.io-Archiv einmalig umstellen

Schließe Retromind. Verbinde den ursprünglichen Archivdatenträger. Behalte eine vollständige Sicherung und den bisherigen Retromind-Build, bis du die Prüfung im neuen Build abgeschlossen hast. Die Datensicherung im Programm enthält Metadaten. Die Installer gehören in deine separate Dateisicherung.

Verwende das Skript unter 64-Bit-Linux mit Python 3 auf einem Dateisystem mit `flock`, atomarem Umbenennen und `O_TMPFILE`. Angaben zur Vorschau und Fehler erscheinen im Terminal. Falls ein Dateisystem die nötigen Operationen ablehnt, bleibt das Protokoll für einen erneuten Versuch oder Rückweg erhalten. Es kann kein Programm gleichzeitig mit demselben Profil geöffnet sein. Die Pfade müssen absolut sein. Gib als Archivwurzel den Ordner `itch.io` an. Die Datenwurzel enthält `app_settings.json` und `State`.

Diese Befehle funktionieren in fish. Passe die ersten beiden Pfade an.

```fish
set archive_root '/pfad/zu/Spielearchiv/itch.io'
set profile_root '/pfad/zu/Retromind-Daten'
python3 build/migrate-itch-archive.py --archive-root "$archive_root" --data-root "$profile_root"
```

Die Vorschau listet Pfade, Paketgrößen und SHA-256-Prüfsummen. Behebe gemeldete Konflikte im bisherigen Build. Dazu gehören offene oder pausierte Aufträge, ausstehende Bereinigungen, widersprüchliche Belege und belegte Zielordner. Führe die Vorschau danach noch einmal aus. Kopiere den Wert hinter `Plan`.

```fish
set migration_plan 'hier-den-Planwert-eintragen'
python3 build/migrate-itch-archive.py --archive-root "$archive_root" --data-root "$profile_root" --apply --expect-plan "$migration_plan"
python3 build/migrate-itch-archive.py --archive-root "$archive_root" --data-root "$profile_root" --verify
```

Das Skript schreibt das Rückwegprotokoll nach `State/itch-archive-migration-<Archiv-ID>.json` im Profil, bevor es ein Paket umbenennt. Bewahre es auf. Nach einer Unterbrechung kannst du den gleichen Umstellungsbefehl erneut ausführen. Für den Rückweg schließe Retromind und verwende denselben Planwert.

```fish
python3 build/migrate-itch-archive.py --archive-root "$archive_root" --data-root "$profile_root" --rollback --expect-plan "$migration_plan"
```

Der Rückweg prüft den aktuellen Stand. Spätere Änderungen, etwa ein zusätzlich archiviertes Paket, können ihn blockieren. Dann bleiben die Daten erhalten. Verwende bei Bedarf deine vorab erstellte Dateisicherung mit dem passenden älteren Build. Das Skript meldet `Stand: new` nach einer geprüften Umstellung und `Stand: old` nach einem geprüften Rückweg. Der Rückweg kann leere neue Spiel- oder Plattformordner zurücklassen.

Öffne nach der Umstellung das Archiv im neuen Build. Prüfe ein Paket und teste eine Offlineinstallation. Erstelle anschließend eine neue Metadatensicherung. Bewahre alte Sicherungen unverändert mit dem passenden alten Build auf.

# One-time itch.io archive migration

Close Retromind, reconnect the original archive drive and keep a complete file backup and the older Retromind build. Run the fish commands above with the absolute path to the `itch.io` archive and to the profile containing `app_settings.json` and `State`. The tool needs 64-bit Linux, Python 3, and a filesystem that supports `flock`, atomic rename operations and `O_TMPFILE`.

Run the preview first. It lists paths, package sizes and SHA-256 checksums. Resolve open jobs, cleanup or conflicting files using the old build. Preview again and copy the plan value before using `--apply`. Run `--verify` to check the result. After an interruption, repeat the same apply command or close Retromind and use `--rollback` with that plan value. Keep the saved rollback journal under the profile's `State` folder. Later changes can prevent a safe rollback. In that case, use the earlier file backup and the corresponding build.

Open the new build, check a package, try an offline install and make a fresh metadata backup. Keep the old backups with the older build.
