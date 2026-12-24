# Foto Studio – Plan

Nachbau der Bedienung von MAGIX Photo Manager 10 und Photo Designer 7 in einer App für Windows 11.
Nur für den privaten Gebrauch, mit eigenem Namen, eigenen Symbolen und eigenem Code.

## Entscheidungen

- C# mit WPF (.NET 10), deutsch, als Ordner mit EXE ohne Installation nutzbar
- Klassischer Aufbau hat Vorrang vor moderner Optik; „Verwalten“ dunkelgrau, „Bearbeiten“ hellgrau
- Alles lokal: kein Konto, kein Upload
- Bis 100.000 Fotos (JPG, PNG, HEIC); bei RAW wird das enthaltene, von der Kamera entwickelte JPG benutzt; ist es klein, entwickelt Windows zum Bearbeiten
- Originale werden nie verändert, Bearbeitungen als neue Datei daneben; Löschen nur in den Papierkorb
- Sterne, Kategorien und Alben in einer Datenbank, mit automatischer Sicherung und Export
- Fotosicherung auf eine andere Festplatte als gewöhnliche Dateien; dort wird nie etwas gelöscht oder überschrieben;
  monatliche Erinnerung als Leiste, abschaltbar im Menü „Datei“
- Fotos auf abgezogenen Platten bleiben als „nicht verbunden“ sichtbar
- Eigene Projektdatei für Texte und Ebenen, nur auf ausdrückliches Speichern
- Gesichtserkennung nur lokal und erst nach Start von Hand; Gesichter und Namen lassen sich komplett löschen
- Videos nur als Vorschaubild, Wiedergabe im Standardplayer; Drucken über den Windows-Dialog

- Muss auch für Einsteiger leicht bedienbar sein: Der einfache Modus mit großen beschrifteten Knöpfen ist die Vorgabe,
  alles Weitere liegt hinter „Mehr Funktionen“. Neue Funktionen kommen zuerst in den erweiterten Modus.
  Inzwischen auch im einfachen Modus: „Etwas entfernen“, „Als Gemälde“ und „Collage“

## Version 1

**Verwalten:** Ordner, Fotos & Videos, Kalender, Kategorien, Datenbank, Alben, Dateiinformation, Vorschau,
Filmstreifen/Miniaturen/Liste, Sterne, Suche, Vollbild-Diashow, Kameraimport, Optimieren

**Bearbeiten:** Zuschneiden, Drehen, Helligkeit, Farbe, Schärfe, 1 Klick, rote Augen, Klonpinsel,
Auswahl mit selektiver Korrektur, Text, einfache Ebenen, etwa zehn Effekte, Rückgängig

**Version 2:** Duplikatsuche (fertig), Stapelverarbeitung (fertig), Gesichtserkennung (fertig), Panorama (fertig), Kunstfilter (fertig), Objektentfernung (fertig), Foto-Collage (fertig), Fotos sichern (fertig)

**Entfällt:** Brennen, Online-Album, Fotobestellung, Photoshop-Plug-ins

## Stand

1. Klickbarer Entwurf – fertig und freigegeben
2. Funktionen „Verwalten“ – fertig, samt Import vom Handy per USB-Kabel (MTP, nur lesend). Mit echtem Handy noch zu prüfen
3. Funktionen „Bearbeiten“ – fertig. Projektdatei `.fotoprojekt` = ZIP aus PNG und JSON

Daten (Datenbank, Vorschaubilder, Sicherungen, fehler.log): `%LOCALAPPDATA%\FotoStudio`

Selbsttest: `FotoStudio.exe --selbsttest <neuer Ordner> [alltag|editor|gross|doppelt|stapel|einfach|panorama|gesichter|raw|collage|sichern]` (Ergebnis in `ergebnis.txt`, dazu Bildschirmfotos)
