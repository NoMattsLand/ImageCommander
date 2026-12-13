using System.Security.Cryptography;

namespace ImageCommander.Logic.Recognition.Faces;

/// <summary>The two ONNX models from the OpenCV model zoo (Apache 2.0), downloaded once into the app data folder.</summary>
public static class FaceModels
{
    public sealed record Model(string FileName, string Url, string Sha256, long Size);

    /// <summary>YuNet: finds faces and five landmarks (eyes, nose tip, mouth corners). Input 640×640.</summary>
    public static readonly Model Detector = new(
        "face_detection_yunet_2023mar.onnx",
        "https://github.com/opencv/opencv_zoo/raw/main/models/face_detection_yunet/face_detection_yunet_2023mar.onnx",
        "8f2383e4dd3cfbb4553ea8718107fc0423210dc964f9f4280604804ed2552fa4",
        232_589);

    /// <summary>SFace: 128 numbers per aligned 112×112 face; similar faces point in similar directions.</summary>
    public static readonly Model Recognizer = new(
        "face_recognition_sface_2021dec.onnx",
        "https://github.com/opencv/opencv_zoo/raw/main/models/face_recognition_sface/face_recognition_sface_2021dec.onnx",
        "0ba9fbfa01b5270c96627c4ef784da859931e02f04419c829e83484087c34e79",
        38_696_353);

    /// <summary>Stored with every scanned picture; a different value means the picture was scanned with other models.</summary>
    public const string Version = "yunet2023mar+sface2021dec";

    public const string Attribution = "Gesichtsmodelle: YuNet und SFace aus dem OpenCV Model Zoo, Apache 2.0";

    public static long TotalSize => Detector.Size + Recognizer.Size;

    public static bool IsAvailable(string directory) =>
        new[] { Detector, Recognizer }.All(m =>
            new FileInfo(Path.Combine(directory, m.FileName)) is { Exists: true } f && f.Length == m.Size);

    public static string PathOf(string directory, Model model) => Path.Combine(directory, model.FileName);

    /// <summary>Downloads the missing models (about 37 MB) and checks their SHA-256.</summary>
    public static async Task DownloadAsync(string directory, Action<string>? status = null, CancellationToken ct = default)
    {
        Directory.CreateDirectory(directory);
        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(15) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("ImageCommander/1.0");

        foreach (var model in new[] { Detector, Recognizer })
        {
            var target = PathOf(directory, model);
            if (new FileInfo(target) is { Exists: true } existing && existing.Length == model.Size) continue;

            var tmp = target + ".tmp";
            using (var response = await http.GetAsync(model.Url, HttpCompletionOption.ResponseHeadersRead, ct))
            {
                response.EnsureSuccessStatusCode();
                await using var source = await response.Content.ReadAsStreamAsync(ct);
                await using var file = File.Create(tmp);
                var buffer = new byte[81920];
                long done = 0, lastReport = 0;
                int read;
                while ((read = await source.ReadAsync(buffer, ct)) > 0)
                {
                    await file.WriteAsync(buffer.AsMemory(0, read), ct);
                    done += read;
                    if (done - lastReport > 512 * 1024)
                    {
                        lastReport = done;
                        status?.Invoke($"Lade {model.FileName}… {done * 100 / model.Size} %");
                    }
                }
            }

            string hash;
            await using (var check = File.OpenRead(tmp))
                hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(check, ct));
            if (hash != model.Sha256)
            {
                File.Delete(tmp);
                throw new InvalidDataException($"{model.FileName}: Prüfsumme stimmt nicht, Download verworfen.");
            }
            File.Move(tmp, target, overwrite: true);
        }
    }
}
