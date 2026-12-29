module comicviewer.Catalog

open System
open System.Threading
open Google.Cloud.Firestore

// Reads the index that the downloader's /jobs/index job keeps in Firestore, and holds
// all of it in memory. A few thousand comics fit easily, and Firestore has no text search.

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
}

type Catalog = {
    // Newest first.
    Strips: Strip list
    StripsById: Map<string, Strip>
    ImagesById: Map<string, Image>
    // Slug and display name, by name.
    Comics: (string * string) list
    LoadedAt: DateTimeOffset
}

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

    { Id = first.Image.Id
      Slug = first.Slug
      Comic = first.Comic
      PublishedAt = first.DownloadedAt
      Day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(first.DownloadedAt, timeZone).DateTime)
      Images = parts |> List.map (fun part -> part.Image)
      Captions = parts |> List.choose (fun part -> part.Caption)
      Text = parts |> List.map (fun part -> part.Text) |> String.concat "\n" }

let private groupParts (entries: Entry list) =
    let addEntry entry strips =
        match strips with
        | (next :: _ as parts) :: rest when next.DownloadedAt - entry.DownloadedAt <= maxPartGap -> (entry :: parts) :: rest
        | _ -> [ entry ] :: strips

    List.foldBack addEntry (entries |> List.sortBy (fun entry -> entry.DownloadedAt)) []

let build loadedAt (entries: Entry list) =
    let strips =
        entries
        |> List.groupBy (fun entry -> entry.Slug)
        |> List.collect (snd >> groupParts)
        |> List.map toStrip
        |> List.sortByDescending (fun strip -> strip.PublishedAt)

    { Strips = strips
      StripsById = strips |> List.map (fun strip -> strip.Id, strip) |> Map.ofList
      ImagesById = entries |> List.map (fun entry -> entry.Image.Id, entry.Image) |> Map.ofList
      Comics = strips |> List.map (fun strip -> strip.Slug, strip.Comic) |> List.distinctBy fst |> List.sortBy snd
      LoadedAt = loadedAt }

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

// New comics arrive every few hours, so a short delay before they show is fine.
let private maxAge = TimeSpan.FromMinutes 10.0

type Store(firestore: FirestoreDb) =
    let gate = new SemaphoreSlim(1, 1)
    let mutable current: Catalog option = None

    let fresh () =
        current |> Option.filter (fun catalog -> DateTimeOffset.UtcNow - catalog.LoadedAt < maxAge)

    member _.Get() =
        task {
            match fresh () with
            | Some catalog -> return catalog
            | None ->
                do! gate.WaitAsync()

                try
                    // Another request may have loaded it while this one waited.
                    match fresh () with
                    | Some catalog -> return catalog
                    | None ->
                        let! snapshot = firestore.Collection("comics").GetSnapshotAsync()
                        let catalog = snapshot.Documents |> Seq.map toEntry |> Seq.toList |> build DateTimeOffset.UtcNow
                        current <- Some catalog
                        return catalog
                finally
                    gate.Release() |> ignore
        }
