# GOG-Importassistent, Etappe 2c.4

Die schnelle Vorschau verwendet die vorhandene GOG-Kontobibliothek, die Besitzliste und lokale Hinweise. Ordner- und Installer-Dateinamen werden mit der Kontobibliothek verglichen. Marker, vorhandene Paketbelege und bereits ermittelte Produktdaten ergänzen die Vorschau. Plausible Namenstreffer bleiben vorläufig, wenn ein zweiter belastbarer Hinweis fehlt oder mehrere Produkte infrage kommen. Die Sammelauswahl kann eindeutige Treffer markieren. Das Speichern bestätigt ausschließlich die ausgewählten Ordnerzuordnungen.

## Nachprüfung und Übernahme

Die Nachprüfung ist für eine ausgewählte Zeile oder gesammelt für offene Fälle verfügbar. Sie fragt Produktdetails nur für die Kandidaten dieser Fälle ab. Eine plausible Plattform, eine ausdrücklich benannte Sprache und die Dateigrößen grenzen mögliche Installergruppen ein. Eine gerundete Größe kann zusätzliche Variantenhinweise liefern, wenn bereits ein passender Installername, ein Marker oder ein Paketbeleg vorliegt. Mehrere allein von einer gemeinsamen Dateigröße gestützte Varianten bleiben offen. Downlinks liefern Dateinamen für den Vorschlag. Die Nachprüfung öffnet keine Installerdateien und fragt keine Prüfsummen ab.

Basisprodukt und DLC können ein Verzeichnis teilen, wenn ihre Beziehung aus Providerdaten oder vorhandenen Zuordnungen bekannt ist. Fehlt diese Information, bleibt der Fall offen und zeigt den Grund an. Widersprüche beziehen sich auf die betroffenen Pfade und Produktnachweise. Die kompakte Liste zeigt Auswahl, relativen Pfad, Produkt, Status und Hinweise. Der Detailbereich nennt Gründe für vorläufige, konkurrierende und nicht bewertbare Treffer.

**Verifizieren und übernehmen** ist eine gesondert bestätigte Aktion für bestätigte Zuordnungen. Sie verwendet weiterhin den vorhandenen Prüf- und Übernahmepfad. Anbieterprüfsummen und zulässige historische Belege bestimmen die Nachweisqualität. MD5 und SHA-256 werden gemeinsam gelesen. Bereits publizierte Paketbelege und die Dateistempel ermöglichen die Fortsetzung, ohne unveränderte registrierte Pakete erneut zu hashen. Dabei kann die Anwendung weiterhin Provider-Metadaten anfragen. Die Verzeichniszuordnung allein begründet weder Paketverwaltung noch Bereinigungsrechte.

## Zwischenstand

Der lokale Zwischenstand liegt unter `Cache/Gog/archive-import-preview.json` im Retromind-Profil. Der Importassistent ersetzt die JSON-Datei nach dem Schreiben atomar. Eine gehashte Konto-ID, Wurzel samt Geräte- und Inode-Identität und die relevanten Manifestzuordnungen binden die Datei an den zuletzt geprüften Kontext. Nach einem Neustart berechnet die Anwendung die Vorschläge aus dem aktuellen Dateisystem und den gespeicherten Metadaten neu.

Die Datei enthält im Wesentlichen Produkt-, Varianten- und Dateinamenmetadaten, Vorschläge, noch offene Pfade und gegebenenfalls den Retry-After-Zeitpunkt. Token, Antwortkörper und signierte URLs bleiben außerhalb der Datei. Fehlende Downlink-Adressen werden bei der Fortsetzung nur für Produkte mit noch offenen Dateiteilen erneut aufgelöst. Die Wiederverwendung von Kontodaten und einzelnen Produktinformationen ist auf 24 Stunden begrenzt. Ältere Informationen dienen allenfalls als vorläufige Hinweise. Bei ungültigen oder fremden Daten wird die Vorschau aus dem aktuellen Kontext neu aufgebaut.

Ein Fehler oder Abbruch lässt bisherige Ergebnisse und offene Schritte erhalten. Das normale Schließen des Archivfensters wartet auf das Ende der abgebrochenen Nachprüfung. HTTP 403 stoppt die sequenzielle Verarbeitung, bis der Anwender sie ausdrücklich fortsetzt. HTTP 429 sperrt eine Fortsetzung bis zum Zeitpunkt aus Retry-After. Bei einer abgelehnten Kontositzung kann der Anwender sich erneut anmelden. Ein ungelöster Einzelfall kann außerhalb einer aktiven Zugriffsbeschränkung ausdrücklich offengelassen werden. Eine abgeschlossene Nachprüfung ohne offene Kandidaten oder das Verwerfen der Vorschau entfernt den Zwischenstand. Ein aktiver Retry-After-Zeitpunkt bleibt dabei wirksam.

Das Quellarchiv wird in beiden Vorschauphasen nur gelesen. Für eine unbestätigte Wurzel werden keine Volume-Marker, Manifeste oder Paketbelege erstellt. Der Zwischenstand entfällt, wenn der Profilpfad innerhalb des ausgewählten Quellarchivs liegt.

## Synthetischer Vergleich

Beide Stände verwendeten dieselben 3.000 Kontoprodukte, 382 Ordner und 1.321 Dateisystemeinträge. Der bisherige Ablauf stammt aus `90af485`. Zur synthetischen Kontobibliothek gehören 2.640 Produkte ohne Bezug zum Archiv. Die folgenden Werte zählen beobachtete HTTP-Antworten. Weder der Netzservice noch die wirkliche Sammlung wurden für diesen Vergleich verwendet.

| Phase | Bibliothek | Besitz | Produkt | Downlink | Prüfsumme | Gesamt |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Bisherige Vorschau | 1 | 1 | 3.000 | 400 | 0 | 3.402 |
| Schnelle Vorschau | 1 | 1 | 0 | 0 | 0 | 2 |
| Gezielte Nachprüfung | 0 | 0 | 210 | 230 | 0 | 440 |
| Verifikation nach Bestätigung | 0 | 1 | 300 | 340 | 340 | 981 |
| Erneute Verifikation mit Paketbelegen | 0 | 1 | 300 | 340 | 340 | 981 |

Die schnelle Vorschau lieferte 150 korrekte eindeutige und 150 vorläufige Vorschläge. Nach der Nachprüfung waren es wie im bisherigen Ablauf 300 korrekte eindeutige Vorschläge und 30 mehrdeutige Einträge. 50 unbelegte Fälle blieben zur Prüfung offen. In diesem Fixture wurde kein falscher eindeutiger Vorschlag gefunden. Beide Vorschauphasen öffneten null Installerdateien und lasen null Nutzdatenbytes. Die bestätigte Verifikation erstellte 300 Paketbelege und las 286.690 Bytes in 340 Lesedurchläufen. Der erneute Aufruf behielt alle 300 Belege bei null Installeröffnungen und null gelesenen Nutzdatenbytes.

## Grenzen des Verfahrens

Beliebige historische Dateinamen können ohne bekannte Produktspur offen bleiben. Ähnliche Titel und Editionen brauchen zusätzliche Hinweise. Für fortgesetzte Nachprüfungen gibt es einen Zwischenstand pro Profil. Einzelne bereits beantwortete Anfragen können nach einem abrupten Prozessabbruch seit der letzten atomaren Speicherung erneut anfallen. Die Nachprüfung nutzt dieselbe sequenzielle Verarbeitung und leitet aus HTTP 403 weder eine Quote noch eine Wartezeit ab.

Der authentifizierte Live-Test mit der produktiven Sammlung steht zur Abnahme durch den Anwender bereit. Die Vorschau und die gezielte Nachprüfung werden getrennt ausgelöst und gemessen.

## Abnahmevorbereitung

- `dotnet build Retromind.csproj -c Release` lief ohne Warnungen und Fehler.
- Die vollständige Testsuite bestand mit 3684 Tests im Netzwerk-Namespace mit ausschließlich Loopback. Darin bestanden 21 Importassistent-Tests.
- Neun GOG-Mount-Tests wurden separat mit aktivierten privaten Mount-Fixtures ausgeführt und bestanden. Dazu gehörte der Nur-Lese-Mount ohne Marker oder Manifest bei einem Zwischenstand im Profil.
- Das lokale Linux-x86_64-AppImage wurde im vorhandenen Bookworm-Builder erstellt und per SHA-256 sowie durch Vergleich des entpackten Programms mit der Veröffentlichung des Builders geprüft.
- Der Test im privaten virtuellen Desktop bestätigte die manuell ausgelöste Vorschau, die getrennten Aktionen, null Installer-Nutzdatenzugriffe und unveränderte synthetische Dateien.
- Am produktiven Archivpfad wurden ausschließlich die Metadaten des privaten Nur-Lese-Mounts geprüft.
