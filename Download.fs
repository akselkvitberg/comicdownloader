module comicdownloader.Download

open System.Net.Http
open System.Runtime.CompilerServices
open System.Security.Cryptography
open System
open System.Threading.Tasks
open SixLabors.ImageSharp
open SixLabors.ImageSharp.PixelFormats
open Microsoft.Extensions.Logging
open Comics

let private getFileName (bytes: byte array) =
    let startsWith (signature: byte array) =
        bytes.AsSpan().StartsWith(ReadOnlySpan signature)

    let extension =
        if startsWith [| 0xFFuy; 0xD8uy; 0xFFuy |] then ".jpg"
        elif startsWith [| 0x42uy; 0x4Duy |] then ".bmp"
        elif startsWith [| 0x47uy; 0x49uy; 0x46uy |] then ".gif"
        elif startsWith "RIFF"B && bytes.Length >= 12 && bytes.AsSpan(8, 4).SequenceEqual(ReadOnlySpan "WEBP"B) then ".webp"
        else ".png"

    DateTime.Now.ToString("yyyy.MM.dd") + extension

let private getHash comicName (bytes: byte array) =
    use image = Image.Load<Rgba32>(bytes)

    let pixelBytes =
        Array.create<byte> (image.Width * image.Height * Unsafe.SizeOf<Rgba32>()) 0uy

    image.CopyPixelDataTo(pixelBytes)
    MD5.HashData(pixelBytes) |> Convert.ToBase64String

let private formatDownloadError comicName (exn: exn) =
    let message = $"Comic download failed for {comicName}: {exn.Message}"

    if message.Length > 4000 then
        message.Substring(0, 4000)
    else
        message

// Sources such as SlackWyrm fail now and then and recover by the next run, so a
// comic only alerts once it has failed this many runs in a row. It then stays
// quiet until it has recovered.
let private failuresBeforeAlert = 3

// Alerted is missing from state stored by older versions, which reads as false.
type FailureState = { Count: int; Alerted: bool }

let private noFailures = { Count = 0; Alerted = false }

let private loadFailures comicName storageContext =
    BlobClient.load<FailureState> "failures" comicName storageContext
    |> Option.defaultValue noFailures

let private storeFailures comicName (state: FailureState) storageContext =
    BlobClient.store "failures" comicName state storageContext |> ignore

let downloadImages (logger: ILogger) (storageContext: StorageContext.Context) =
    let httpClient = new HttpClient()
    
    logger.LogInformation "Loading settings"

    let oneDriveSettings =
        BlobClient.load<OneDrive.OneDriveSettings> "settings" "onedrive" storageContext

    let telegramSettings =
        BlobClient.load<Telegram.TelegramSettings> "settings" "telegram" storageContext

    logger.LogInformation(
        "Settings loaded. OneDrive configured: {HasOneDriveSettings}. Telegram configured: {HasTelegramSettings}.",
        Option.isSome oneDriveSettings,
        Option.isSome telegramSettings
    )

    let processImage comicName (bytes: byte array) (caption: string option) =
        task {
            logger.LogInformation("Downloaded {ByteCount} bytes for {ComicName}", [| box bytes.Length; box comicName |])
            let fileName = getFileName bytes
            let hash = getHash comicName bytes

            if BlobClient.exists comicName hash storageContext then
                logger.LogInformation("Skipping {ComicName} because hash {Hash} already exists", [| box comicName; box hash |])
                ()
            else
                logger.LogInformation("New comic detected for {ComicName}; writing filename {FileName} with hash {Hash}", [| box comicName; box fileName; box hash |])

                let! oneDriveResult = OneDrive.uploadFile logger oneDriveSettings comicName fileName bytes

                match oneDriveResult with
                | Ok _ -> logger.LogInformation("OneDrive upload succeeded for {ComicName}", [| box comicName |])
                | Error error -> logger.LogWarning(error, "OneDrive upload returned an error for {ComicName}", [| box comicName |])

                let! telegramResult = Telegram.sendMessage logger telegramSettings bytes caption

                match telegramResult with
                | Ok _ -> logger.LogInformation("Telegram image send succeeded for {ComicName}", [| box comicName |])
                | Error error -> logger.LogWarning(error, "Telegram image send returned an error for {ComicName}", [| box comicName |])

                // The stored object marks the comic as processed, so leave it out when the
                // send failed and let the next run try again.
                if Result.isOk telegramResult || Option.isNone telegramSettings then
                    BlobClient.storeBinary comicName hash bytes storageContext |> ignore
                    logger.LogInformation("Stored {ComicName} bytes in object storage under hash {Hash}", [| box comicName; box hash |])
        }

    // An unreadable or unwritable state must not hide a failure, so it alerts at once.
    let recordFailure comicName =
        try
            let previous = loadFailures comicName storageContext
            let state = { previous with Count = previous.Count + 1 }
            storeFailures comicName state storageContext
            state
        with exn ->
            logger.LogWarning(exn, "Could not update the failure state for {ComicName}", [| box comicName |])
            { Count = failuresBeforeAlert; Alerted = false }

    let markAlerted comicName state =
        try
            storeFailures comicName { state with Alerted = true } storageContext
        with exn ->
            logger.LogWarning(exn, "Could not store that {ComicName} has alerted", [| box comicName |])

    let clearFailures comicName =
        try
            if loadFailures comicName storageContext <> noFailures then
                storeFailures comicName noFailures storageContext
        with exn ->
            logger.LogWarning(exn, "Could not reset the failure state for {ComicName}", [| box comicName |])

    let handleFailure comicName (exn: exn) =
        task {
            let state = recordFailure comicName

            // ERROR logs trigger the alert email, so only the alerting run logs one.
            if state.Count < failuresBeforeAlert || state.Alerted then
                logger.LogWarning(exn, "Could not download {ComicName}; failed run {FailureCount} in a row", [| box comicName; box state.Count |])
            else
                logger.LogError(exn, "Could not download {ComicName}", comicName)

                let! telegramResult =
                    Telegram.sendText logger telegramSettings (formatDownloadError comicName exn)

                // If the message was not delivered, let the next failed run alert again.
                if Result.isOk telegramResult || Option.isNone telegramSettings then
                    markAlerted comicName state
        }

    let downloadComic comicName (downloadFunction: Task<byte array option * string option>) =
        task {
            try
                logger.LogInformation("Starting comic download for {ComicName}", [| box comicName |])
                let! (bytes, caption) = downloadFunction

                match bytes with
                | None ->
                    logger.LogWarning("Skipping {ComicName} because the source returned no image", [| box comicName |])
                | Some bytes ->
                    do! processImage comicName bytes caption

                clearFailures comicName
            with exn ->
                do! handleFailure comicName exn
        }

    // Variant for sources that publish a single strip as multiple images (parts).
    // Each part is processed independently: deduped, stored, and sent on its own.
    let downloadComicMulti comicName (downloadFunction: Task<(byte array * string option) list>) =
        task {
            try
                logger.LogInformation("Starting comic download for {ComicName}", [| box comicName |])
                let! images = downloadFunction

                match images with
                | [] ->
                    logger.LogWarning("Skipping {ComicName} because the source returned no image", [| box comicName |])
                | images ->
                    for (bytes, caption) in images do
                        do! processImage comicName bytes caption

                clearFailures comicName
            with exn ->
                do! handleFailure comicName exn
        }

    task {
        logger.LogInformation("Starting comic download batch")
        do! downloadComic "Lunch TU" (downloadMentorMedier httpClient "tu.no" "lunch")
        do! downloadComic "Dunce" (downloadMentorMedier httpClient "digi.no" "dunce")

        do! downloadComic "XKCD" (downloadXkcd httpClient)

        do! downloadComic "Lunch E24" (downloadE24 httpClient)

        do! downloadComic "Calvin and Hobbes" (downloadFromSourceBucket storageContext "calvin")

        do! downloadComic "The Far Side" (downloadFromSourceBucket storageContext "farside")

        do! downloadComicMulti "SlackWyrm" (downloadSlackWyrm logger httpClient)

        do! downloadComic "Absurdgalleriet" (downloadAbsurdgalleriet httpClient)

        do! downloadComic "Bizarro" (downloadComicsKingdom httpClient "bizarro")

        do! downloadComicMulti "Beetle Moses" (downloadBeetleMoses httpClient)

        do! downloadComic "Swords" (downloadRss httpClient "https://swordscomic.com/comic/feed/")
        
        logger.LogInformation("Comic download batch completed")
    }
