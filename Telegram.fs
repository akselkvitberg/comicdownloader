module comicdownloader.Telegram

open System
open System.Threading.Tasks
open Telegram.Bot
open Telegram.Bot.Exceptions
open Telegram.Bot.Types
open SkiaSharp
open System.Net.Http
open System.IO
open Microsoft.Extensions.Logging

// Sends normally finish within seconds. The 100-second default would let a single
// hung connection use up most of the job's time before a retry.
let client = new HttpClient(Timeout = TimeSpan.FromSeconds 30.0)

type TelegramSettings = {
    ApiKey: string
    User: string
}

let sendText (logger: ILogger) settings (message: string) =
    match settings with
    | None ->
        logger.LogWarning("Skipping Telegram text message because no Telegram settings were found")
        Task.FromResult(Error (exn("No settings")))
    | Some settings ->
        let telegramClient = TelegramBotClient(settings.ApiKey, client)
        task {
            try
                logger.LogInformation("Sending Telegram text message")
                let! _ = telegramClient.SendMessage(settings.User, message)
                logger.LogInformation("Telegram text message sent")
                return Ok "Sent"
            with
                | exn ->
                    logger.LogError(exn, "Telegram text message failed")
                    return Error exn
        }

let private normalizeCaption caption =
    caption
    |> Option.bind (fun text ->
        if String.IsNullOrWhiteSpace(text) then
            None
        elif text.Length > 1024 then
            Some(text.Substring(0, 1024))
        else
            Some text)

// Telegram rejects photos above 10 MB or whose width and height sum to more than 10000.
let private maxPhotoBytes = 10 * 1000 * 1000
let private maxPhotoDimensionSum = 10000
let private resizedMaxSide = 4096

// Returns the original bytes unless Telegram would reject them as a photo.
let fitPhotoLimits (logger: ILogger) (bytes: byte array) =
    let info = ImageDecoder.readSize bytes

    if bytes.Length <= maxPhotoBytes && info.Width + info.Height <= maxPhotoDimensionSum then
        bytes
    else
        use bitmap = ImageDecoder.decode bytes
        use image = SKImage.FromBitmap(bitmap)

        // Never scale up an image that is only too large in bytes.
        let scale = min 1.0 (float resizedMaxSide / float (max info.Width info.Height))
        let scaled side = max 1 (int (round (float side * scale)))
        let target = SKImageInfo(scaled info.Width, scaled info.Height, SKColorType.Rgba8888, SKAlphaType.Opaque)

        // JPEG has no transparency, so draw on white. Mipmaps keep thin lines and
        // lettering intact when scaling down.
        use surface = SKSurface.Create(target)
        surface.Canvas.Clear(SKColors.White)

        surface.Canvas.DrawImage(
            image,
            SKRect.Create(float32 target.Width, float32 target.Height),
            SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear)
        )

        use resized = surface.Snapshot()
        use output = resized.Encode(SKEncodedImageFormat.Jpeg, 90)

        logger.LogInformation(
            "Resized image for Telegram from {Width}x{Height} to {NewWidth}x{NewHeight}",
            info.Width,
            info.Height,
            target.Width,
            target.Height
        )

        output.ToArray()

let private maxSendAttempts = 3

// A 4xx means Telegram rejected the request, so repeating it cannot succeed.
// Timeouts, network failures and 5xx responses are worth another attempt.
let private isTransient (exn: exn) =
    match exn with
    | :? ApiRequestException as apiError -> apiError.ErrorCode >= 500
    | :? RequestException -> true
    | _ -> false

let sendPhoto (logger: ILogger) (telegramClient: ITelegramBotClient) (user: string) (image: byte array) caption =
    let rec attempt number =
        task {
            let! result =
                task {
                    try
                        use ms = new MemoryStream(image)
                        let! _ = telegramClient.SendPhoto(user, InputFile.FromStream(ms), ?caption = caption)
                        return Ok "Sent"
                    with exn ->
                        return Error exn
                }

            match result with
            | Error exn when number < maxSendAttempts && isTransient exn ->
                logger.LogWarning(exn, "Telegram image send attempt {Attempt} of {MaxAttempts} failed; retrying", number, maxSendAttempts)
                do! Task.Delay(TimeSpan.FromSeconds 2.0)
                return! attempt (number + 1)
            | _ -> return result
        }

    attempt 1

let sendMessage (logger: ILogger) settings (image: byte array) caption =
    match settings with
    | None ->
        logger.LogWarning("Skipping Telegram image send because no Telegram settings were found")
        Task.FromResult(Error (exn("No settings")))
    | Some settings ->
        task {
            try
                let telegramClient = TelegramBotClient(settings.ApiKey, client)
                let image = fitPhotoLimits logger image
                let caption = normalizeCaption caption

                logger.LogInformation(
                    "Sending Telegram image with {ByteCount} bytes. Caption included: {HasCaption}",
                    image.Length,
                    Option.isSome caption
                )

                let! result = sendPhoto logger telegramClient settings.User image caption

                match result with
                | Ok _ -> logger.LogInformation("Telegram image sent")
                | Error exn -> logger.LogError(exn, "Telegram image send failed")

                return result
            with
                | exn ->
                    logger.LogError(exn, "Telegram image send failed")
                    return Error exn
        }
