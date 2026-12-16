namespace ImageCommander.Logic.Import;

/// <summary>A folder on the phone (relative to a storage root) to import from.</summary>
public sealed record PhoneSource(string Label, string RelativePath, bool IsWhatsApp);

public static class PhoneSources
{
    /// <summary>Folders searched on every storage of the phone (internal storage and SD card).</summary>
    public static IReadOnlyList<PhoneSource> Get(ImportOptions options)
    {
        var list = new List<PhoneSource>
        {
            new("Camera", "DCIM/Camera", false),

            // Android 11+ keeps WhatsApp media under Android/media, older versions in the storage root.
            new("WhatsApp", "Android/media/com.whatsapp/WhatsApp/Media/WhatsApp Images", true),
            new("WhatsApp", "WhatsApp/Media/WhatsApp Images", true),
            new("WhatsApp Business", "Android/media/com.whatsapp.w4b/WhatsApp Business/Media/WhatsApp Business Images", true),
            new("WhatsApp Business", "WhatsApp Business/Media/WhatsApp Business Images", true),
        };

        if (options.IncludeVideos)
        {
            list.Add(new("WhatsApp", "Android/media/com.whatsapp/WhatsApp/Media/WhatsApp Video", true));
            list.Add(new("WhatsApp", "WhatsApp/Media/WhatsApp Video", true));
            list.Add(new("WhatsApp Business", "Android/media/com.whatsapp.w4b/WhatsApp Business/Media/WhatsApp Business Video", true));
            list.Add(new("WhatsApp Business", "WhatsApp Business/Media/WhatsApp Business Video", true));
        }

        return list;
    }

    public static bool IsWanted(string fileName, ImportOptions options) =>
        MediaFiles.IsMedia(fileName, options.IncludeVideos);

    /// <summary>Sub folders that are never imported: hidden ones (.Statuses, .trashed) and, unless asked for,
    /// WhatsApp's "Sent" folder, which holds copies of pictures you sent yourself.</summary>
    public static bool IsSkippedFolder(string folderName, PhoneSource source, ImportOptions options)
    {
        if (folderName.StartsWith('.')) return true;
        if (source.IsWhatsApp && !options.IncludeWhatsAppSent && folderName.Equals("Sent", StringComparison.OrdinalIgnoreCase))
            return true;
        return false;
    }
}
