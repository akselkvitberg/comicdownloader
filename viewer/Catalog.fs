module comicviewer.Catalog

open System
open System.IO
open System.Net
open System.Threading.Tasks
open Google
open Google.Cloud.Firestore
open Google.Cloud.Storage.V1

// Reads the index that the downloader's /jobs/index job keeps, and holds all of it in memory. A few thousand comics fit easily, and Firestore has no text search.

type Image = {
    Id: string
    ObjectName: string
    ContentType: string
}

// One published strip. Some comics split a strip into several images.
type Strip = {
    Id: string
    Slug: string
    Comic: string
    PublishedAt: DateTimeOffset
    // The date where the reader is.
    Day: DateOnly
    Images: Image list
    Captions: string list
    Text: string
    // Text and captions, ready for searching.
    SearchText: string
}

type Catalog = {
    // Newest first.
    Strips: Strip list
    StripsById: Map<string, Strip>
    ImagesById: Map<string, Image>
    // Slug and display name, by name.
    Comics: (string * string) list
}

// Indexed before they were taken out of the viewer. The first three have public archives,
// and the other two have their own pages (Archive.fs).
let private hidden = set [ "xkcd"; "slackwyrm"; "swords"; "calvinandhobbes"; "thefarside" ]

type Entry = {
    Image: Image
    Slug: string
    Comic: string
    DownloadedAt: DateTimeOffset
    Caption: string option
    Text: string
}

// The images of one strip are stored one after the other in the same run, while runs
// are hours apart.
let private maxPartGap = TimeSpan.FromMinutes 5.0

let private timeZone = TimeZoneInfo.FindSystemTimeZoneById "Europe/Oslo"

let private toStrip (parts: Entry list) =
    let first = List.head parts
    let captions = parts |> List.choose (fun part -> part.Caption)
    let text = parts |> List.map (fun part -> part.Text) |> String.concat "\n"

    { Id = first.Image.Id
      Slug = first.Slug
      Comic = first.Comic
      PublishedAt = first.DownloadedAt
      Day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(first.DownloadedAt, timeZone).DateTime)
      Images = parts |> List.map (fun part -> part.Image)
      Captions = captions
      Text = text
      SearchText = text :: captions |> String.concat " " |> Search.normalize }

let private groupParts (entries: Entry list) =
    let addEntry entry strips =
        match strips with
        | (next :: _ as parts) :: rest when next.DownloadedAt - entry.DownloadedAt <= maxPartGap -> (entry :: parts) :: rest
        | _ -> [ entry ] :: strips

    List.foldBack addEntry (entries |> List.sortBy (fun entry -> entry.DownloadedAt)) []

let build (entries: Entry list) =
    let strips =
        entries
        |> List.groupBy (fun entry -> entry.Slug)
        |> List.collect (snd >> groupParts)
        |> List.map toStrip
        |> List.sortByDescending (fun strip -> strip.PublishedAt)

    { Strips = strips
      StripsById = strips |> List.map (fun strip -> strip.Id, strip) |> Map.ofList
      ImagesById = entries |> List.map (fun entry -> entry.Image.Id, entry.Image) |> Map.ofList
      Comics = strips |> List.map (fun strip -> strip.Slug, strip.Comic) |> List.distinctBy fst |> List.sortBy snd }

let private toEntry (document: DocumentSnapshot) =
    let optional (name: string) =
        match document.TryGetValue<string>(name) with
        | true, value when not (String.IsNullOrWhiteSpace value) -> Some value
        | _ -> None

    { Image =
        { Id = document.Id
          ObjectName = document.GetValue<string>("objectName")
          ContentType = document.GetValue<string>("contentType") }
      Slug = document.GetValue<string>("slug")
      Comic = document.GetValue<string>("comic")
      DownloadedAt = document.GetValue<Timestamp>("downloadedAt").ToDateTimeOffset()
      Caption = optional "caption"
      Text = optional "text" |> Option.defaultValue "" }

let private fromSnapshot (entry: CatalogSnapshot.Entry) =
    { Image =
        { Id = entry.Id
          ObjectName = entry.ObjectName
          ContentType = entry.ContentType }
      Slug = entry.Slug
      Comic = entry.Comic
      DownloadedAt = entry.DownloadedAt
      Caption = entry.Caption
      Text = entry.Text |> Option.defaultValue "" }

// None until the index job has written the file.
let private tryLoadSnapshot (storage: StorageClient) (bucket: string) =
    task {
        try
            use buffer = new MemoryStream()
            let! _ = storage.DownloadObjectAsync(bucket, CatalogSnapshot.objectName, buffer)
            buffer.Position <- 0L
            return CatalogSnapshot.deserialize buffer |> Array.toList |> List.map fromSnapshot |> Some
        with :? GoogleApiException as exn when exn.HttpStatusCode = HttpStatusCode.NotFound ->
            return None
    }

let private loadDocuments (firestore: FirestoreDb) =
    task {
        let! snapshot = firestore.Collection("comics").GetSnapshotAsync()

        return snapshot.Documents |> Seq.map toEntry |> Seq.toList
    }

// Firestore is only connected to when it is needed, since that takes time as well.
let load (storage: StorageClient) bucket (firestore: unit -> FirestoreDb) =
    task {
        let! snapshot = tryLoadSnapshot storage bucket

        let! entries =
            match snapshot with
            | Some entries -> Task.FromResult entries
            | None -> loadDocuments (firestore ())

        return entries |> List.filter (fun entry -> not (Set.contains entry.Slug hidden)) |> build
    }

// New comics arrive every few hours, so a short delay before they show is fine.
let maxAge (_: Catalog) = TimeSpan.FromMinutes 10.0
