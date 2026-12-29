module comicdownloader.ComicIndex

open System
open System.Collections.Generic
open System.Diagnostics
open System.Threading.Tasks
open Google.Api.Gax.Grpc
open Google.Cloud.Firestore
open Google.Cloud.Vision.V1
open Microsoft.Extensions.Logging

// Keeps a searchable record of every stored comic in Firestore: one document per
// image in the app bucket, holding when it was downloaded, its caption and the text
// read from the image. The bucket is the source of truth. This runs apart from the
// download job, so a Firestore or Vision outage cannot hold up a comic.

type Settings = {
    Firestore: FirestoreDb
    Vision: ImageAnnotatorClient
}

let private collectionName = "comics"

let private statusPending = "pending"
let private statusDone = "done"
let private statusFailed = "failed"

// Names of comics stored before the name was kept on the object itself.
// Newer comics carry their own name and do not need to be listed here.
let private legacyNames =
    [ "Lunch TU"
      "Dunce"
      "XKCD"
      "Lunch E24"
      "Calvin and Hobbes"
      "The Far Side"
      "SlackWyrm"
      "Absurdgalleriet"
      "Bizarro"
      "Beetle Moses"
      "Swords" ]
    |> List.map (fun name -> StorageContext.normalize name, name)
    |> Map.ofList

// Vision detects English by itself, but Norwegian needs a hint to get æ, ø and å right.
let private norwegianComics = set [ "lunchtu"; "lunche24"; "dunce"; "absurdgalleriet" ]

let private languageHints slug =
    if Set.contains slug norwegianComics then [ "no" ] else []

// How far behind the newest indexed comic to look for missed ones.
let private overlap = TimeSpan.FromDays 1.0

// Firestore accepts at most 500 writes in one batch.
let private maxBatchSize = 500

// Leaves room inside the 300-second limit of Cloud Run and the scheduler job.
let private ocrTimeBudget = TimeSpan.FromSeconds 200.0
let private ocrCallTimeout = TimeSpan.FromSeconds 30.0
let private maxOcrPerRun = 400
let private ocrParallelism = 4

// A comic is given up after this many failed attempts, but only in a run where another
// comic could be read. Otherwise a long outage would give up on everything waiting.
let private attemptsBeforeGivingUp = 5

// When nothing in a run can be read, the job fails, and so alerts, if this many comics
// failed at once or if one of them has now failed this many runs. A lone comic that
// stays unreadable therefore alerts once, not on every run.
let private errorsBeforeAlert = 5
let private attemptsBeforeAlert = 3

let private toDocument (image: ObjectStore.StoredImage) =
    let slug = image.Name.Split('/')[0]

    let comic =
        image.Comic
        |> Option.orElse (Map.tryFind slug legacyNames)
        |> Option.defaultValue slug

    dict [
        "comic", box comic
        "slug", box slug
        "objectName", box image.Name
        "contentType", box image.ContentType
        "downloadedAt", box (Timestamp.FromDateTimeOffset image.CreatedAt)
        "caption", (image.Caption |> Option.map box |> Option.defaultValue null)
        "text", null
        "ocrStatus", box statusPending
        "ocrAttempts", box 0
    ]

let private addMissing (logger: ILogger) (settings: Settings) storageContext =
    task {
        let comics = settings.Firestore.Collection(collectionName)
        let! newest = comics.OrderByDescending("downloadedAt").Limit(1).GetSnapshotAsync()

        // An empty index has no newest comic, so the first run covers the whole bucket.
        let since =
            newest.Documents
            |> Seq.tryHead
            |> Option.map (fun document -> document.GetValue<Timestamp>("downloadedAt").ToDateTimeOffset() - overlap)
            |> Option.defaultValue DateTimeOffset.MinValue

        // Oldest first, so a run that stops halfway is picked up where it left off.
        let batches =
            ObjectStore.listImages storageContext
            |> List.filter (fun image -> image.CreatedAt >= since)
            |> List.sortBy (fun image -> image.CreatedAt)
            |> List.chunkBySize maxBatchSize

        let mutable added = 0

        for images in batches do
            let references = images |> List.map (fun image -> comics.Document(image.Name.Replace('/', '_')))
            let! snapshots = settings.Firestore.GetAllSnapshotsAsync(references)

            let existing =
                snapshots
                |> Seq.filter (fun snapshot -> snapshot.Exists)
                |> Seq.map (fun snapshot -> snapshot.Id)
                |> Set.ofSeq

            let missing =
                List.zip references images
                |> List.filter (fun (reference, _) -> not (Set.contains reference.Id existing))

            if not (List.isEmpty missing) then
                let batch = settings.Firestore.StartBatch()

                for reference, image in missing do
                    batch.Create(reference, toDocument image) |> ignore

                let! _ = batch.CommitAsync()
                added <- added + missing.Length

        logger.LogInformation("Added {AddedCount} comics to the index", [| box added |])
        return added
    }

type private OcrOutcome =
    | Read
    | Rejected
    | Errored of DocumentSnapshot * exn
    | OutOfTime

let private readText (logger: ILogger) (settings: Settings) (storageContext: StorageContext.Context) (document: DocumentSnapshot) =
    task {
        let objectName = document.GetValue<string>("objectName")

        let update status (text: string) =
            document.Reference.UpdateAsync(
                dict [ "ocrStatus", box status; "text", box text; "ocrAt", box FieldValue.ServerTimestamp ]
            )

        try
            let image = Image.FromUri($"gs://{storageContext.BucketName}/{objectName}")
            let imageContext = ImageContext()
            imageContext.LanguageHints.AddRange(languageHints (document.GetValue<string>("slug")))

            let! annotation =
                settings.Vision.DetectDocumentTextAsync(
                    image,
                    imageContext,
                    CallSettings.FromExpiration(Google.Api.Gax.Expiration.FromTimeout ocrCallTimeout)
                )

            // No annotation means the image has no text in it.
            let text =
                match annotation with
                | null -> ""
                | annotation -> annotation.Text.Trim()

            let! _ = update statusDone text
            return Read
        with
        // Vision cannot read this image, and trying again would give the same answer.
        | :? AnnotateImageException as exn when exn.Response.Error.Code = int Grpc.Core.StatusCode.InvalidArgument ->
            logger.LogWarning(exn, "Vision rejected {ObjectName}", [| box objectName |])
            let! _ = update statusFailed null
            return Rejected
        // Anything else may pass, so the comic stays pending for the next run.
        | exn ->
            logger.LogWarning(exn, "Could not read the text in {ObjectName}", [| box objectName |])
            return Errored(document, exn)
    }

// Counts the failed attempt on each comic and gives up on those that keep failing.
// Returns the new attempt counts.
let private recordErrors (logger: ILogger) (settings: Settings) othersWorked (documents: DocumentSnapshot list) =
    task {
        let batch = settings.Firestore.StartBatch()

        let attempts =
            documents
            |> List.map (fun document ->
                let attempts = document.GetValue<int>("ocrAttempts") + 1
                let givenUp = othersWorked && attempts >= attemptsBeforeGivingUp

                if givenUp then
                    logger.LogWarning("Giving up on {ObjectName} after {AttemptCount} attempts", [| box (document.GetValue<string>("objectName")); box attempts |])

                batch.Update(
                    document.Reference,
                    dict [
                        "ocrAttempts", box attempts
                        "ocrStatus", box (if givenUp then statusFailed else statusPending)
                    ]
                )
                |> ignore

                attempts)

        let! _ = batch.CommitAsync()
        return attempts
    }

let private readPending (logger: ILogger) (settings: Settings) storageContext =
    task {
        let elapsed = Stopwatch.StartNew()

        let! pending =
            settings.Firestore
                .Collection(collectionName)
                .WhereEqualTo("ocrStatus", statusPending)
                .Limit(maxOcrPerRun)
                .GetSnapshotAsync()

        let outcomes = List<OcrOutcome>()

        for documents in pending.Documents |> Seq.chunkBySize ocrParallelism do
            if elapsed.Elapsed < ocrTimeBudget then
                let! results = documents |> Array.map (readText logger settings storageContext) |> Task.WhenAll
                outcomes.AddRange results
            else
                outcomes.AddRange(documents |> Array.map (fun _ -> OutOfTime))

        let count predicate = outcomes |> Seq.filter predicate |> Seq.length
        let read = count (function Read -> true | _ -> false)
        let rejected = count (function Rejected -> true | _ -> false)
        let errors = outcomes |> Seq.choose (function Errored(document, exn) -> Some(document, exn) | _ -> None) |> Seq.toList

        logger.LogInformation(
            "Read the text of {ReadCount} comics; {RejectedCount} rejected, {ErrorCount} errors, {SkippedCount} left for lack of time",
            [| box read; box rejected; box errors.Length; box (count (function OutOfTime -> true | _ -> false)) |]
        )

        match errors with
        | [] -> ()
        | (_, first) :: _ ->
            let othersWorked = read > 0 || rejected > 0
            let! attempts = recordErrors logger settings othersWorked (List.map fst errors)

            if not othersWorked && (errors.Length >= errorsBeforeAlert || List.contains attemptsBeforeAlert attempts) then
                raise (InvalidOperationException($"Text could not be read from any of {errors.Length} comics: {first.Message}", first))
    }

let run (settings: Settings) (logger: ILogger) (storageContext: StorageContext.Context) =
    task {
        let! _ = addMissing logger settings storageContext
        do! readPending logger settings storageContext
    }
