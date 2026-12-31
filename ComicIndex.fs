module comicdownloader.ComicIndex

open System
open System.Collections.Generic
open System.Diagnostics
open System.Runtime.ExceptionServices
open System.Text.RegularExpressions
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

let private comicsCollection = "comics"

// One document per image in the source bucket, which holds all of Calvin and Hobbes and
// The Far Side. The viewer shows these as archives of their own.
let private archiveCollection = "archive"

// Left out of the index: the first three have public archives, and the strips of the
// other two are in the archive collection.
let private notIndexed = set [ "xkcd"; "slackwyrm"; "swords"; "calvinandhobbes"; "thefarside" ]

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
let private norwegianComics =
    set [
        "lunchtu"; "lunche24"; "dunce"; "absurdgalleriet"
        // Imported, and no longer downloaded.
        "hjalmar"; "lunchvg"; "nemi"; "pondus"; "rutetid"; "storefri"; "tegnehanne"; "vggjesteserie"
    ]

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

let private slugOf (image: ObjectStore.StoredImage) = image.Name.Split('/')[0]

let private toDocument (image: ObjectStore.StoredImage) =
    let slug = slugOf image

    let comic =
        image.Comic
        |> Option.orElse (Map.tryFind slug legacyNames)
        |> Option.defaultValue slug

    dict [
        "comic", box comic
        "slug", box slug
        "objectName", box image.Name
        "contentType", box image.ContentType
        "downloadedAt", box (image.PublishedAt |> Option.defaultValue image.CreatedAt |> Timestamp.FromDateTimeOffset)
        "caption", (image.Caption |> Option.map box |> Option.defaultValue null)
        "text", null
        "ocrStatus", box statusPending
        "ocrAttempts", box 0
    ]

// Creates the documents that do not exist yet and returns how many there were.
let private createMissing (settings: Settings) (collection: CollectionReference) (documents: (string * IDictionary<string, objnull>) list) =
    task {
        let mutable added = 0

        for chunk in documents |> List.chunkBySize maxBatchSize do
            let references = chunk |> List.map (fun (id, _) -> collection.Document(id))
            let! snapshots = settings.Firestore.GetAllSnapshotsAsync(references)

            let existing =
                snapshots
                |> Seq.filter (fun snapshot -> snapshot.Exists)
                |> Seq.map (fun snapshot -> snapshot.Id)
                |> Set.ofSeq

            let missing =
                List.zip references chunk
                |> List.filter (fun (reference, _) -> not (Set.contains reference.Id existing))

            if not (List.isEmpty missing) then
                let batch = settings.Firestore.StartBatch()

                for reference, (_, fields) in missing do
                    batch.Create(reference, fields) |> ignore

                let! _ = batch.CommitAsync()
                added <- added + missing.Length

        return added
    }

let private addMissing (logger: ILogger) (settings: Settings) storageContext =
    task {
        let comics = settings.Firestore.Collection(comicsCollection)
        let! newest = comics.OrderByDescending("downloadedAt").Limit(1).GetSnapshotAsync()

        // An empty index has no newest comic, so the first run covers the whole bucket.
        let since =
            newest.Documents
            |> Seq.tryHead
            |> Option.map (fun document -> document.GetValue<Timestamp>("downloadedAt").ToDateTimeOffset() - overlap)
            |> Option.defaultValue DateTimeOffset.MinValue

        // Oldest first, so a run that stops halfway is picked up where it left off.
        let! added =
            ObjectStore.listImages storageContext
            |> List.filter (fun image -> image.CreatedAt >= since && not (Set.contains (slugOf image) notIndexed))
            |> List.sortBy (fun image -> image.CreatedAt)
            |> List.map (fun image -> image.Name.Replace('/', '_'), toDocument image)
            |> createMissing settings comics

        logger.LogInformation("Added {AddedCount} comics to the index", [| box added |])
    }

// The names the download job looks for: {series}_{yyyyMMdd}_{part}.
let private archiveName = Regex(@"^(calvin|farside)_\d{8}_\d+$")

// The archive hardly ever changes, so its documents are only compared one by one when
// there are fewer of them than images.
let private addMissingFromArchive (logger: ILogger) (settings: Settings) bucketName storageContext =
    task {
        let archive = settings.Firestore.Collection(archiveCollection)
        let names = ObjectStore.listNames bucketName storageContext |> List.filter archiveName.IsMatch
        let! indexed = archive.Count().GetSnapshotAsync()

        if indexed.Count.GetValueOrDefault() < int64 names.Length then
            let! added =
                names
                |> List.map (fun name ->
                    name,
                    dict [
                        "slug", box (name.Split('_')[0])
                        "objectName", box name
                        "text", null
                        "ocrStatus", box statusPending
                        "ocrAttempts", box 0
                    ])
                |> createMissing settings archive

            logger.LogInformation("Added {AddedCount} comics to the archive index", [| box added |])
    }

type private OcrOutcome =
    | Read
    | Rejected
    | Errored of DocumentSnapshot * exn
    | OutOfTime

let private readText (logger: ILogger) (settings: Settings) (bucketName: string) (document: DocumentSnapshot) =
    task {
        let objectName = document.GetValue<string>("objectName")

        let update status (text: string) =
            document.Reference.UpdateAsync(
                dict [ "ocrStatus", box status; "text", box text; "ocrAt", box FieldValue.ServerTimestamp ]
            )

        try
            let image = Image.FromUri($"gs://{bucketName}/{objectName}")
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

let private readPending (logger: ILogger) (settings: Settings) (elapsed: Stopwatch) (collectionName: string) bucketName =
    task {
        let! pending =
            settings.Firestore
                .Collection(collectionName)
                .WhereEqualTo("ocrStatus", statusPending)
                .Limit(maxOcrPerRun)
                .GetSnapshotAsync()

        let outcomes = List<OcrOutcome>()

        for documents in pending.Documents |> Seq.chunkBySize ocrParallelism do
            if elapsed.Elapsed < ocrTimeBudget then
                let! results = documents |> Array.map (readText logger settings bucketName) |> Task.WhenAll
                outcomes.AddRange results
            else
                outcomes.AddRange(documents |> Array.map (fun _ -> OutOfTime))

        let count predicate = outcomes |> Seq.filter predicate |> Seq.length
        let read = count (function Read -> true | _ -> false)
        let rejected = count (function Rejected -> true | _ -> false)
        let errors = outcomes |> Seq.choose (function Errored(document, exn) -> Some(document, exn) | _ -> None) |> Seq.toList

        logger.LogInformation(
            "Read the text of {ReadCount} in {Collection}; {RejectedCount} rejected, {ErrorCount} errors, {SkippedCount} left for lack of time",
            [| box read; box collectionName; box rejected; box errors.Length; box (count (function OutOfTime -> true | _ -> false)) |]
        )

        match errors with
        | [] -> ()
        | (_, first) :: _ ->
            let othersWorked = read > 0 || rejected > 0
            let! attempts = recordErrors logger settings othersWorked (List.map fst errors)

            if not othersWorked && (errors.Length >= errorsBeforeAlert || List.contains attemptsBeforeAlert attempts) then
                raise (InvalidOperationException($"Text could not be read from any of {errors.Length} comics: {first.Message}", first))
    }

let private countKey = "count"
let private lastReadKey = "last-read"

let private lastReadText (timestamps: Timestamp seq) =
    timestamps
    |> Seq.map (fun timestamp -> timestamp.ToDateTimeOffset())
    |> Seq.sortDescending
    |> Seq.tryHead
    |> Option.map (fun time -> time.ToString "O")
    |> Option.defaultValue ""

let private fingerprint (count: int64) lastRead =
    Map [ countKey, string count; lastReadKey, lastRead ]

let private toSnapshotEntry (document: DocumentSnapshot) : CatalogSnapshot.Entry =
    let optional (name: string) =
        match document.TryGetValue<string>(name) with
        | true, value when not (String.IsNullOrWhiteSpace value) -> Some value
        | _ -> None

    { Id = document.Id
      ObjectName = document.GetValue<string>("objectName")
      ContentType = document.GetValue<string>("contentType")
      Slug = document.GetValue<string>("slug")
      Comic = document.GetValue<string>("comic")
      DownloadedAt = document.GetValue<Timestamp>("downloadedAt").ToDateTimeOffset()
      Caption = optional "caption"
      Text = optional "text" }

// Writes the file that the viewer loads the index from. Building it reads every document,
// so that is only done when the number of comics or the time a text was last read differs
// from what the file was built from. Comparing with the file itself, and not with what
// this run did, means that a run that failed before writing it is made up for by the next.
let refreshSnapshot (logger: ILogger) (settings: Settings) (storageContext: StorageContext.Context) =
    task {
        let comics = settings.Firestore.Collection(comicsCollection)
        let! count = comics.Count().GetSnapshotAsync()
        let! latest = comics.OrderByDescending("ocrAt").Limit(1).GetSnapshotAsync()

        let ocrTimes (documents: DocumentSnapshot seq) =
            documents
            |> Seq.choose (fun document ->
                match document.TryGetValue<Timestamp>("ocrAt") with
                | true, value -> Some value
                | _ -> None)

        let current = fingerprint (count.Count.GetValueOrDefault()) (lastReadText (ocrTimes latest.Documents))

        if ObjectStore.loadMetadata CatalogSnapshot.objectName storageContext <> Some current then
            let! all = comics.GetSnapshotAsync()
            let data = all.Documents |> Seq.map toSnapshotEntry |> Seq.toArray |> CatalogSnapshot.serialize
            let written = fingerprint (int64 all.Count) (lastReadText (ocrTimes all.Documents))
            ObjectStore.storeWithMetadata CatalogSnapshot.objectName CatalogSnapshot.contentType written data storageContext
            logger.LogInformation("Wrote {ComicCount} comics to the catalog file", [| box all.Count |])
    }

let run (settings: Settings) (logger: ILogger) (storageContext: StorageContext.Context) =
    task {
        let elapsed = Stopwatch.StartNew()
        do! addMissing logger settings storageContext

        // New comics must reach the viewer even when their text could not be read.
        let! failure =
            task {
                try
                    do! readPending logger settings elapsed comicsCollection storageContext.BucketName
                    return None
                with exn ->
                    return Some(ExceptionDispatchInfo.Capture exn)
            }

        do! refreshSnapshot logger settings storageContext
        failure |> Option.iter (fun failure -> failure.Throw())

        // Last, so that new comics never wait for the archive.
        match storageContext.CalvinAndHobbesBucketName with
        | Some bucketName ->
            do! addMissingFromArchive logger settings bucketName storageContext
            do! readPending logger settings elapsed archiveCollection bucketName
        | None -> ()
    }
