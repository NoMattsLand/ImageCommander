# ImageCommander

Windows (WPF) app for the family photo archive (default `E:\AltPc\___bilder\Camera\Photos\<year>\`):

- **Synch** copies new pictures from Android phones into year folders (`Photos\<year>`) as soon as a phone is plugged in.
- **Duplikate** finds identical pictures in the archive.
- **Ähnliche Bilder** finds series of pictures taken close together that look alike (bursts, the same motif shot several times) and marks the best one.
- **Ausrichtung** finds pictures stored sideways and turns them upright.
- **Bilder ansehen** makes the archive searchable by place, time and person, shown as a list or as picture tiles, with preview and video playback,
  and collects pictures in **albums** that can be copied into their own folders.
- **Personen** finds the faces in the pictures, groups them, and lets you name people to search by person.
- **Einstellungen** hides every picture showing chosen people.

The tabs are on the left side of the window.

## Navigation

**Import** (phone sync and folder import) → **Analyse** (time and place, rating, similarity data and faces, ticked
and run in one go) → **Bereinigung** (tabs Duplikate finden, Ähnliche Bilder, Ausrichtung korrigieren) →
**Gesichter und Personen** (naming the faces found) → **Bilder ansehen** (tabs Bilder ansehen, Ereignisse, Karte) →
**Einstellungen**.

## Synch

1. Connect the phone by USB, unlock it and choose **File transfer**.
2. The phone appears in the list; click **Add phone** once. From then on it imports automatically on every connect.

What is copied, from internal storage and SD card:

- `DCIM/Camera`
- WhatsApp and WhatsApp Business images (both the Android 11+ location under `Android/media` and the old one in the storage root), except the `Sent` folder unless enabled
- videos only if **Include videos** is ticked

The year comes from the date in the file name (`20250312_143000.jpg`, `IMG-20250312-WA0001.jpg`), else from the phone's file date.

How copies stay safe:

- Each file is written to a hidden `.icpartial` file next to its target, checked for the full size, and only then renamed. Pulling the cable, a locked phone, a full disk or closing the app never leaves a half-written picture.
- A transfer that hangs for 60 s counts as a lost connection. Read errors are retried 3 times.
- Every imported file is recorded per phone in a ledger, so the next connection continues where the last one stopped, and pictures you delete from the archive are not copied again.
- A picture already in the year folder with the same name and size is skipped. A different picture with the same name (WhatsApp numbers per day, per phone) is saved as `name (1).jpg`.
- Known duplicates (see below) and pictures whose content is already in the archive under another name are not copied.

## Duplikate

**Duplikate suchen** computes the CRC32 of every picture in the year folders (`Photos\<year>`, nothing else: not
`Alben`, not photo book exports or other folders) and groups files with the same CRC and size. Entries of other
folders left by older versions are removed when the archive is opened.
CRCs are cached and only recomputed for new or changed files. Every name of a duplicate group is kept, even after
you delete a copy, so the sync does not bring the deleted copy back. Nothing is deleted automatically;
**Zeigen** opens the file in Explorer.

## Ähnliche Bilder

Compares capture time, place and content. The content comes from the rating (Analyse → **Bewertung**, needs the
rating model), which stores two things per picture next to its score:

- a **difference hash** (64 bits from a 9×8 grey version): nearly equal for the same picture, also scaled down or
  recompressed (WhatsApp), and for burst shots;
- the **CLIP embedding** (512 numbers, stored as 16-bit floats, 1 KB per picture): similar for the same scene framed
  differently.

**Ähnliche suchen** compares every picture with those taken up to **Zeitabstand** later (1 min – 1 day, default 5 min)
and links them if the hashes differ in few bits or the embeddings are close enough (**Ähnlichkeit**: Streng ≤ 6 bits /
cosine ≥ 0.95, Normal ≤ 10 / 0.92, Locker ≤ 14 / 0.85). Linked pictures form a series. Pictures with GPS positions more
than 1 km apart are never linked; pictures dated only by their file date are left out (that date is often the copy
time); copies of one content count once (those are **Duplikate**). The best picture of a series (sharp first, then the
highest rating, then the largest) is marked green.

- **Nur bestes behalten** marks the other pictures of a series, **Überall nur bestes behalten** does that for all
  series; marked pictures go to the recycle bin only after **Markierte löschen** and a question. A series always keeps
  one picture.
- A click on a picture shows it big on the right (with Löschen, Öffnen, Im Explorer, Ähnliche im Archiv); arrow keys
  go to the next picture, space marks it, a double click opens it.
- **Ähnliche im Archiv** on any picture shows the 60 pictures of the whole archive that look most like it, with their
  similarity. With **zeitnahe bevorzugen**, pictures from around the same time move up.
- Pictures rated before this existed have no hash and embedding yet. Analyse → **Ähnlichkeit ergänzen** rates them
  once more (about as long as the first rating); the tab shows how many can be compared. The automatic analysis after
  a sync does not do this, but every newly rated picture gets both.

- **Aufräumen…** looks for pictures that are rarely worth keeping: screenshots, documents and receipts, memes and
  sayings, accidental shots (pocket, floor) and blurry pictures. It needs the rating (embeddings) and the content text
  model. Results show as groups; **Alle markieren** and **Markierte löschen** (recycle bin, after a question) as above.
  Check before deleting: a photo of a screen counts as a screenshot.

## Ereignisse

**Ereignisse suchen** splits the timeline into **Reisen** (pictures more than 40 km from home, without a pause of more
than a day and a half; home is where most GPS pictures were taken; pictures without GPS count with the nearest GPS
picture within 12 hours) and **Anlässe** (at least 15 pictures with a time, at most two hours apart: parties,
outings). Each shows its dates and cover pictures; **Zeigen** opens the days in Bilder ansehen. **Speichern…** keeps
the event as an album under a name (date and place are suggested, e.g. "2024-08-10 bis 14.08. Palma, Alcúdia
(España)"), optionally also as a folder of copies. A saved event shows its name on later searches and has
**Album zeigen**, **Umbenennen…** (album and folder) and **Als Ordner**. Stored in `_photo-index.db` (`saved_events`).

## Karte

All pictures with a GPS position on an OpenStreetMap map, as circles that merge when zoomed out. Drag to move, mouse
wheel to zoom, double click zooms in. A click on a circle shows its pictures in Bilder ansehen; **Bilder im
Ausschnitt zeigen** shows everything in the visible part. The map tiles are loaded from openstreetmap.org (only the
map, no pictures leave the PC) and cached in `%AppData%\ImageCommander\tiles` for 30 days. The circles are fixed to the
map, so they stay the same while moving it and only change when zooming.

**Zeitleiste** shows the trips from Ereignisse as a route: home, the places of each trip in order, home again, with
arrows on every leg. ▶ plays it: a little car (a plane on legs over 700 km) drives the route, the driven part turns
orange, and the panel shows date, place and its best picture (a click shows the pictures of that place). The slider
picks any point; ◀ ▶ jump between places; the list picks all trips of a year, all trips, or one trip.

## Ausrichtung

**Bilder suchen** lists every JPEG whose pixels are stored sideways or upside down and only appear upright because
of the EXIF orientation tag. Programs that ignore the tag (TVs, old viewers, some websites) show them sideways.
Each entry shows the picture as stored and as it will look. **Ausrichtung korrigieren** turns one picture;
**Verlustfrei korrigieren** turns all pictures that can be turned without quality loss and leaves the rest alone;
**Neu komprimiert korrigieren** turns the rest. Turning sets the tag to upright:

- 90° and 180° turns of pictures whose size is a multiple of 16 pixels are lossless. All others (sizes like
  4032×2268, mirrored pictures) are decoded and saved again at JPEG quality 95, which is often much larger.
- The new file is written next to the old one, checked, and only then replaces it. File dates are kept.
- Turning changes the CRC and size. The table `crc_files` in `_photo-index.db` keeps the old CRC and size with the file
  (`original_crc`, `original_size`), so the sync still recognises the phone's original and does not copy it again.
- Faces found in the picture, and their names, move with it to the new content (`_photo-index.db`), so a turned
  picture is not scanned again and keeps its people.

## Bilder ansehen

- **Fotos analysieren** reads the capture time (camera EXIF / video creation time, else the date in the file name,
  else the file date) and the GPS position of every picture and video. Later runs read only new or changed files;
  a sync that copied pictures updates the index automatically.
- **Ortsdaten laden** downloads the [GeoNames](https://www.geonames.org) place list once (cities1000, about 10 MB,
  CC BY 4.0). Place names are then assigned offline: place, nearby city, state and country.
- **Search**: place, city, state, country (local or English name, or country code) or part of the file name, plus an
  optional date range. Without dates the search covers all years. The year, place and person lists on the left apply
  a filter with one click; the selected entry always shows the active filter.
- **Ansicht**: **Liste** (text only), **Liste mit Bildern** (a small picture per row) or **Kacheln** (a grid of
  pictures; the slider or Ctrl + mouse wheel sets their size, 80–400 px). Also **Neueste/Älteste zuerst**,
  **Datum unter Bildern** and **Vorschau rechts** (off gives the tiles the whole width). The choices are saved.
  In the tiles, arrow keys, Page Up/Down, Home/End move the selection; Enter or a double click opens the picture.
- **Fast with many pictures**: list and tiles are virtualized (only rows on screen exist; the tiles are laid out as
  rows of as many pictures as fit), and only those load their picture. Pictures are decoded in the background,
  scaled down while decoding (or from the thumbnail the camera stored in the file), newest request first, so fast
  scrolling does not queue up pictures no longer on screen; the last ~200 MB of decoded pictures stay in memory.
- **Preview**: pictures are shown upright (EXIF orientation); videos play in place with an embedded VLC
  (play/pause, seek, mute). **Karte** opens the position in OpenStreetMap.
- **Several pictures**: Ctrl-click adds or removes a picture, Shift-click marks a range (in all three views).
- **Inhalt** searches by what is in the picture ("Hund am Strand", "Schnee", "Geburtstagstorte"), in German or
  English. It uses the CLIP text model (about 65 MB, downloaded once when first used, checked by SHA-256) against the
  CLIP embeddings the rating stored, so only rated pictures are found. Results come best match first and combine
  with every other filter; **Treffer** sets how loose a match may be (wenige, genaue / normal / viele, auch ungefähre).
  German words are translated with a small built-in word list; for unusual words English works best.
- **Ähnliche zeigen** (right click on one or more marked pictures) shows the pictures that look most like them.
- **Beste Auswahl…** picks the best N pictures of the current search (rating, sharp, no near-copies, spread over the
  days) and saves them as an album, e.g. for a photo book or "best of 2025".
- **Gespeicherte Suchen** stores the current search with all filters under a name (smart album): the list updates
  itself as new pictures arrive. Stored in `_photo-index.db` (`saved_searches`).
- **An diesem Tag** (shown when there are any) lists pictures taken on today's date in earlier years.
- **Preview**: named people on the picture, with their age then if their birthday is set (Personen).

### Alben

An album is a named list of pictures; the pictures stay where they are in the archive.

- **Neu** (above the album list) creates an album. Add pictures by dragging them onto the album in the list (all marked
  pictures go), or with a right click: **Zu Album hinzufügen**, or **Neues Album mit Auswahl…**.
- Click an album to see its pictures (combinable with place, time and person); right click on pictures there:
  **Aus Album entfernen**. Right click on an album: **Umbenennen…**, **Löschen…** (the pictures stay; the album folder
  only goes to the recycle bin if you say so), **Ordner erstellen / aktualisieren**, **Ordner öffnen**.
- **Ordner aktualisieren** creates `<archive>\Alben\<album name>` (e.g. `E:\AltPc\___bilder\Camera\Alben\Urlaub`) and
  copies the album's pictures into it; with no album selected it does this for all albums. Later runs copy only new
  pictures and pictures changed since (e.g. turned in Ausrichtung). Two pictures with the same file name are saved as
  `name.jpg` and `name (1).jpg`. Files in the folder that do not (or no longer) belong to the album are listed in a
  warning and only moved to the **recycle bin** if you agree; otherwise they stay and the rest is updated anyway.
- **Ordner automatisch aktualisieren**: every change to an album (adding, removing, renaming) is copied to its folder
  right away, and all album folders are checked once when the app starts. Removing still asks first.
- Renaming an album renames its folder. Characters Windows does not allow in folder names become `_`.
- Fotos analysieren, Duplikate and Ausrichtung look only in `Photos`: the `Alben` copies do not show up twice, and files directly in the archive folder or in other folders there are ignored.
- Albums are stored per archive in `_photo-index.db` (by the picture's path); a picture that is gone from the archive
  stays in the album and is reported as missing when the folder is updated.

## Personen

Everything runs on this PC; no picture leaves it.

- **Modelle laden** downloads two face models once (about 37 MB, from the
  [OpenCV model zoo](https://github.com/opencv/opencv_zoo), Apache 2.0, checked by SHA-256):
  YuNet finds faces and their eyes, nose and mouth; SFace turns each face into a fingerprint of 128 numbers.
- **Gesichter** (a checkbox in Analyse, run by **Analysieren** after time and place) looks for faces in every picture
  not scanned yet, and puts similar faces into groups. Pictures are known by their content (CRC32 and size), so
  renamed, moved or copied pictures are not scanned again. The first run takes roughly 15–30 minutes for 50,000
  pictures; later runs, and the run after every sync, only scan new pictures. Pictures Windows cannot decode
  (e.g. HEIC without the HEIF extension) are counted as unreadable and not tried again.
- **Naming**: pick an unnamed group, type a name, **Benennen**. All faces of a group start selected; click a wrong
  face to deselect it (it is dimmed with a red border). Only the selected faces get the name; the deselected ones leave
  the group, go to **Unbekannt** and are not suggested for that person again. **Unbekannt** (top of the group list)
  holds every unnamed face that is in no group; select faces there and name them by hand, or drag them onto a name
  in the person list (Ctrl/Shift-click to mark several, then drag one of them: all marked faces go).
- **Pages**: a person, group or Unbekannt with more than 600 faces is shown 600 at a time (**Zurück** / **Weiter**).
- **Person list**: each person shows their best confirmed face, round (groups show theirs square).
- **Picture**: next to the faces, the picture of the first face (or the one clicked last) is shown with the face
  marked in yellow; **Öffnen** / **Im Explorer** open it. A name that already
  exists joins both; that is how several groups of the same person become one. Faces of new pictures that look like a named person are suggested
  for that person (blue border, "zu prüfen") until you **Bestätigen** them. **Nicht diese Person** removes a face
  and keeps it from being suggested for that person again; **Ignorieren** hides the selected faces (strangers, misdetections). For a person, click faces (Ctrl or Shift
  for several) to act on just those.
- **Fotos zeigen** opens the person's pictures in Bilder ansehen, where the person combines with place and time.
- **Name filtern** above the person list shows only names containing the text (case and accents ignored); Enter
  selects the first, Esc clears it.
- **Geburtstag**: with a birthday set, the timeline and the preview in Bilder ansehen show the age on the picture.
- **Oft zusammen mit** lists the people most often on the same pictures; a click shows the pictures with both.
- **Zeitleiste**: one face per year (confirmed faces first, the clearest one), click to open the picture.

## Einstellungen

**Ausgeblendete Personen** lists every named person. Tick a person and no picture showing them appears anywhere
in the app: not in the search, tiles and preview of Bilder ansehen, not among the faces and groups in Personen (faces of other
people from those pictures included), not as a preview in Ausrichtung (the row stays, so the picture can still be
turned, but shows "ausgeblendet"), and they are not counted in the year, place and person lists. Only confirmed
faces count: a picture merely suggested for the person stays visible until the suggestion is confirmed. Hidden people
leave the Personen list; untick them here to bring them back. Giving a person the name of a hidden one joins them
and hides both. The setting is stored per archive in `_photo-index.db` (`persons.hidden`); the files are not touched.
Duplikate shows only file names and is not affected.

## Files the app writes

| File | Where | Content |
|---|---|---|
| `settings.json` | `%AppData%\ImageCommander\` | destination folder, options, added phones |
| `ledgers\<serial>.txt` | `%AppData%\ImageCommander\` | files already imported per phone |
| `logs\<date>.log` | `%AppData%\ImageCommander\` | daily activity log |
| `geonames\` | `%AppData%\ImageCommander\` | downloaded GeoNames place data |
| `models\` | `%AppData%\ImageCommander\` | downloaded models (faces: YuNet, SFace; rating; CLIP text model with its vocabulary for the content search) |
| `tiles\` | `%AppData%\ImageCommander\` | cached OpenStreetMap map tiles (Karte) |
| `_photo-index.db` | archive root | SQLite: capture time, GPS and place per file; faces (fingerprint, 96 px thumbnail) and names per picture content; rating, difference hash and CLIP embedding per picture content (`quality_scans`); hidden people and birthdays (`persons`); albums; saved searches (`saved_searches`); CRC per file (`crc_files`) and duplicate groups (`duplicate_groups`, `duplicate_files`) |
| `Alben\<album>\` | archive root | copies of the album pictures (only after **Ordner aktualisieren** or with automatic update) |

## Structure

```
ImageCommander.slnx
src/
  ImageCommander.Logic/            class library, no UI
    Devices/
      IPhoneConnection.cs          phone file system abstraction (+ PhonePath helpers)
      MtpPhoneConnection.cs        Android over MTP (Windows Portable Devices)
      DeviceMonitor.cs             polls for phones, raises arrived/removed events
    Import/
      PhoneImporter.cs             copy pipeline: temp file, size check, rename, retries, disconnect handling
      PhoneSources.cs              phone folders to import (Camera, WhatsApp)
      MediaFiles.cs                which extensions are pictures / videos
      ImportLedger.cs              per-phone record of imported files
      YearResolver.cs              date from file names (FileNameDate) and target year
    Alignment/
      Orientation.cs               finds pictures stored sideways, turns them upright
    Duplicates/
      CrcIndex.cs                  CRC cache and duplicate groups (tables in _photo-index.db)
      DuplicateScanner.cs          scans the archive and finds duplicate groups
    Recognition/
      PhotoMetadataReader.cs       capture time and GPS from EXIF / QuickTime
      GeoNamesGeocoder.cs          offline reverse geocoding, GeoNames download
      PhotoIndex.cs                _photo-index.db (SQLite): storage and search
      PhotoIndexer.cs              brings the index up to date with the archive
      PhotoIndex.Faces.cs          faces, groups and people in _photo-index.db
      PhotoIndex.Albums.cs         albums and their pictures in _photo-index.db
      PhotoIndex.Content.cs        content filter (clipsim), map area, on this day, two people; timeline data
      PhotoIndex.SavedSearches.cs  saved searches
      PhotoIndex.Profile.cs        birthdays, often together, face timeline, people on a picture
      Content/
        ContentModels.cs           CLIP text model, vocabulary and merges download
        ClipTokenizer.cs           CLIP byte-pair tokenizer
        ClipTextEncoder.cs         text → CLIP embedding (query is translated, put in prompts, averaged)
        SearchTranslation.cs       German → English search words
        JunkFinder.cs              screenshots, documents, memes, accidental and blurry pictures (zero-shot)
      Events/
        EventFinder.cs             trips (away from home) and occasions (busy hours); name suggestion
        TripRoute.cs               trips as a route of places for the map timeline
      PhotoIndex.SavedEvents.cs    saved events (event → album)
      Similar/
        BestSelection.cs           best N pictures: rating, sharpness, no near-copies, spread over days
      Faces/
        FaceModels.cs              model download and check
        BgrImage.cs                picture decoding (WIC), orientation, scaling
        FaceDetector.cs            YuNet face detection
        FaceAligner.cs             cuts faces out upright at 112×112
        FaceEmbedder.cs            SFace fingerprint, similarity
        FaceAnalyzer.cs            detection + fingerprint + thumbnail for one picture
        FaceIndexer.cs             scans new pictures in parallel
        FaceClusterer.cs           groups similar faces, suggests named people
    Albums/
      AlbumFolderSync.cs           copies an album into Alben\<name>, finds files that do not belong; recycle bin
    Infrastructure/
      AppSettings.cs               settings, AppData paths, file log
      ArchiveLayout.cs             archive folders (Photos\<year>, Alben); scans look only in Photos
  ImageCommander.UI/               WPF app (MVVM without framework)
    MainWindow.xaml                left navigation: Import, Analyse, Bereinigung (Duplikate finden, Ähnliche Bilder, Ausrichtung korrigieren), Gesichter und Personen, Bilder ansehen (Bilder ansehen, Ereignisse, Karte), Einstellungen
    ViewModels/
      MainViewModel.cs             settings, device events, sync sessions, log
      PhoneViewModel.cs            one phone card in Synch
      DuplicatesViewModel.cs       Duplikate tab
      RecognitionViewModel.cs      Bilder ansehen tab: analysis, search, lists, view options, tiles, preview, marking
      RecognitionViewModel.Albums.cs  albums in Bilder ansehen: list, filter, adding, folders
      RecognitionViewModel.Content.cs  content search, more like these, best of, on this day
      RecognitionViewModel.SavedSearches.cs  saved searches (menu, JSON state)
      ContentService.cs            loads (and downloads) the CLIP text model once
      EventsViewModel.cs           Ereignisse tab
      MapViewModel.cs              Karte tab
      MapViewModel.Timeline.cs     Zeitleiste: route choice, slider, playing
      PeopleViewModel.Profile.cs   birthday, often together, timeline
      TextPrompt.cs                small dialog asking for a name
      ThumbnailLoader.cs           background picture decoding with memory cache
      PeopleViewModel.cs           Personen tab: face search, groups, naming
      SettingsViewModel.cs         Einstellungen tab: hidden people
      Mvvm.cs                      ObservableObject, RelayCommand
    Controls/
      VideoPlayer.xaml             embedded VLC player
      MapView.cs                   OpenStreetMap tile map with picture circles
tests/
  ImageCommander.Logic.Tests/      xUnit tests for the logic (simulated phone, generated EXIF files)
```

Dependencies: [MediaDevices](https://github.com/Bassman2/MediaDevices) (MTP),
[MetadataExtractor](https://github.com/drewnoakes/metadata-extractor-dotnet) (EXIF/QuickTime),
Microsoft.Data.Sqlite, System.IO.Hashing (CRC32), Microsoft.ML.OnnxRuntime and System.Numerics.Tensors (faces),
[LibVLCSharp](https://code.videolan.org/videolan/LibVLCSharp) with VideoLAN.LibVLC.Windows (video playback;
only the 64-bit VLC is shipped, about 110 MB).

## Next steps

Recognition was planned in three steps, all running locally (no cloud, the photos stay on the PC):

1. ~~Time and place~~ (done: Bilder ansehen tab)
2. ~~People~~ (done: Personen tab)
3. ~~Content search~~ (done: **Inhalt** in Bilder ansehen, with the local CLIP text model)

Smaller open points:

- State names come in English from GeoNames ("Lower Saxony"); could be translated via GeoNames' alternate names.
- The Synch tab is in English, Duplikate and Bilder ansehen in German; pick one language.
- Search results show at most 5,000 hits; videos have no picture in the tiles yet (only a video sign).
- Content search translates German with a word list; words not in it go to CLIP unchanged.

<img width="1783" height="1136" alt="grafik" src="https://github.com/user-attachments/assets/e8f273a0-9964-4ae0-bdcb-448c1c7d43f1" />

<img width="1779" height="1139" alt="grafik" src="https://github.com/user-attachments/assets/684deda5-cda1-41bc-b5c1-e339c880d552" />

<img width="2296" height="511" alt="grafik" src="https://github.com/user-attachments/assets/200785e4-7998-48df-a7e6-2f0bc813717c" />

<img width="1775" height="1128" alt="grafik" src="https://github.com/user-attachments/assets/eccdcbbe-59fb-47bb-8382-a00683421d7a" />

<img width="2286" height="1387" alt="grafik" src="https://github.com/user-attachments/assets/e7c43e4a-7868-48f2-8059-dbca13318eea" />

<img width="2293" height="1384" alt="grafik" src="https://github.com/user-attachments/assets/f27ddaec-d54d-4d4b-9608-dd74f2aff20f" />

## Build

```
dotnet build ImageCommander.slnx
dotnet test ImageCommander.slnx
```

Only one instance of the app runs at a time. While it is running its `bin` folder is locked; build to another
folder then, e.g. `dotnet build src/ImageCommander.UI/ImageCommander.UI.csproj -o E:\temp\ImageCommander`.

To try the app without touching your real settings, set `IMAGECOMMANDER_DATA` to another folder before starting it;
settings, logs, models and map tiles then go there.
