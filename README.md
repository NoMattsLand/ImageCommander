# ImageCommander

Windows (WPF) app for the family photo archive (default `E:\AltPc\___bilder\Camera\<year>\`):

- **Synch** copies new pictures from Android phones into year folders as soon as a phone is plugged in.
- **Duplikate** finds identical pictures in the archive.
- **Erkennung** makes the archive searchable by place and time, with picture preview and video playback.

The tabs are on the left side of the window.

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

**Duplikate suchen** computes the CRC32 of every picture and groups files with the same CRC and size.
CRCs are cached and only recomputed for new or changed files. Every name of a duplicate group is kept, even after
you delete a copy, so the sync does not bring the deleted copy back. Nothing is deleted automatically;
**Zeigen** opens the file in Explorer.

## Erkennung

- **Fotos analysieren** reads the capture time (camera EXIF / video creation time, else the date in the file name,
  else the file date) and the GPS position of every picture and video. Later runs read only new or changed files;
  a sync that copied pictures updates the index automatically.
- **Ortsdaten laden** downloads the [GeoNames](https://www.geonames.org) place list once (cities1000, about 10 MB,
  CC BY 4.0). Place names are then assigned offline: place, nearby city, state and country.
- **Search**: place, city, state, country (local or English name, or country code) or part of the file name, plus an
  optional date range. Without dates the search covers all years. The year and place lists on the left apply a filter
  with one click; the selected entry always shows the active filter.
- **Preview**: pictures are shown upright (EXIF orientation); videos play in place with an embedded VLC
  (play/pause, seek, mute). **Karte** opens the position in OpenStreetMap.

## Files the app writes

| File | Where | Content |
|---|---|---|
| `settings.json` | `%AppData%\ImageCommander\` | destination folder, options, added phones |
| `ledgers\<serial>.txt` | `%AppData%\ImageCommander\` | files already imported per phone |
| `logs\<date>.log` | `%AppData%\ImageCommander\` | daily activity log |
| `geonames\` | `%AppData%\ImageCommander\` | downloaded GeoNames place data |
| `_crc-index.json` | archive root | CRC per file and duplicate groups |
| `_photo-index.db` | archive root | SQLite: capture time, GPS and place per file |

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
    Duplicates/
      CrcIndex.cs                  _crc-index.json: CRC cache and duplicate groups
      DuplicateScanner.cs          scans the archive and finds duplicate groups
    Recognition/
      PhotoMetadataReader.cs       capture time and GPS from EXIF / QuickTime
      GeoNamesGeocoder.cs          offline reverse geocoding, GeoNames download
      PhotoIndex.cs                _photo-index.db (SQLite): storage and search
      PhotoIndexer.cs              brings the index up to date with the archive
    Infrastructure/
      AppSettings.cs               settings, AppData paths, file log
  ImageCommander.UI/               WPF app (MVVM without framework)
    MainWindow.xaml                left tab navigation with Synch, Duplikate, Erkennung
    ViewModels/
      MainViewModel.cs             settings, device events, sync sessions, log
      PhoneViewModel.cs            one phone card in Synch
      DuplicatesViewModel.cs       Duplikate tab
      RecognitionViewModel.cs      Erkennung tab: analysis, search, lists, preview
      Mvvm.cs                      ObservableObject, RelayCommand
    Controls/
      VideoPlayer.xaml             embedded VLC player
tests/
  ImageCommander.Logic.Tests/      xUnit tests for the logic (simulated phone, generated EXIF files)
```

Dependencies: [MediaDevices](https://github.com/Bassman2/MediaDevices) (MTP),
[MetadataExtractor](https://github.com/drewnoakes/metadata-extractor-dotnet) (EXIF/QuickTime),
Microsoft.Data.Sqlite, System.IO.Hashing (CRC32),
[LibVLCSharp](https://code.videolan.org/videolan/LibVLCSharp) with VideoLAN.LibVLC.Windows (video playback;
only the 64-bit VLC is shipped, about 110 MB).

## Next steps

Recognition was planned in three steps, all running locally (no cloud, the photos stay on the PC):

1. ~~Time and place~~ (done: Erkennung tab)
2. **People**: find faces (YuNet) and compute a face fingerprint (SFace, both from the OpenCV model zoo, Apache 2.0)
   with ONNX Runtime; group similar faces, name each group once (e.g. "Julia"), then search by person and combine
   it with place and time. Results go into `_photo-index.db`, keyed by CRC so they survive renaming and moving files.
   Estimated first run on the CPU: 30–90 minutes for the archive, afterwards only new pictures.
3. **Content search** (optional): search by what is in the picture ("beach", "dog", "snow") with a local CLIP model.

Smaller open points:

- State names come in English from GeoNames ("Lower Saxony"); could be translated via GeoNames' alternate names.
- The Synch tab is in English, Duplikate and Erkennung in German; pick one language.
- Search results show at most 5,000 hits as a list; a thumbnail grid would make browsing easier.
- The duplicate list has no delete action yet (only **Zeigen** in Explorer).

## Build

```
dotnet build ImageCommander.slnx
dotnet test ImageCommander.slnx
```

Only one instance of the app runs at a time. While it is running its `bin` folder is locked; build to another
folder then, e.g. `dotnet build src/ImageCommander.UI/ImageCommander.UI.csproj -o E:\temp\ImageCommander`.
