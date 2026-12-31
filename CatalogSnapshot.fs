module CatalogSnapshot

open System
open System.IO
open System.Text.Json

// The whole comic index as one file in the app bucket. The index job writes it and the
// viewer reads it, since fetching every document from Firestore takes seconds and is
// billed per document. Compiled into both projects, so that they agree on the format.

// Change the version when the format changes. The viewer reads Firestore until the
// index job has written the new file.
let objectName = "index/catalog-v1.json"

// The index job takes anything in the bucket that is not JSON for a comic.
let contentType = "application/json"

type Entry = {
    Id: string
    ObjectName: string
    ContentType: string
    Slug: string
    Comic: string
    DownloadedAt: DateTimeOffset
    Caption: string option
    Text: string option
}

let serialize (entries: Entry array) = JsonSerializer.SerializeToUtf8Bytes entries

let deserialize (stream: Stream) =
    match JsonSerializer.Deserialize<Entry array>(stream) with
    | null -> invalidOp $"{objectName} is empty"
    | entries -> entries
