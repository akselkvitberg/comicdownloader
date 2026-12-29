module comicviewer.Archive

open System
open Google.Cloud.Firestore

// Comics that ended long ago and are kept complete. Their strips have a number instead
// of a date: the files are named by the day they are sent out, not by when they were drawn.

type Series = { Key: string; Name: string }

let series =
    [ { Key = "calvin"; Name = "Calvin and Hobbes" }
      { Key = "farside"; Name = "The Far Side" } ]

type Item = {
    Number: int
    ObjectName: string
    Text: string
    SearchText: string
}

type Archive = {
    // The strips of each series in order, by series key.
    Items: Map<string, Item array>
    ObjectNames: Set<string>
    // False while the index job is still reading the text of the strips.
    IsComplete: bool
}

type Entry = {
    SeriesKey: string
    ObjectName: string
    Text: string
    IsPending: bool
}

let build (entries: Entry list) =
    let number (entries: Entry list) =
        entries
        // Same length and zero-padded dates, so the names sort by date and part.
        |> List.sortWith (fun a b -> String.CompareOrdinal(a.ObjectName, b.ObjectName))
        |> List.mapi (fun index entry ->
            { Number = index + 1
              ObjectName = entry.ObjectName
              Text = entry.Text
              SearchText = Search.normalize entry.Text })
        |> List.toArray

    { Items = entries |> List.groupBy (fun entry -> entry.SeriesKey) |> List.map (fun (key, entries) -> key, number entries) |> Map.ofList
      ObjectNames = entries |> List.map (fun entry -> entry.ObjectName) |> Set.ofList
      IsComplete = not (List.isEmpty entries) && entries |> List.forall (fun entry -> not entry.IsPending) }

let private toEntry (document: DocumentSnapshot) =
    { SeriesKey = document.GetValue<string>("slug")
      ObjectName = document.GetValue<string>("objectName")
      Text =
        match document.GetValue<string>("text") with
        | null -> ""
        | text -> text
      IsPending = document.GetValue<string>("ocrStatus") = "pending" }

let load (firestore: FirestoreDb) =
    task {
        let! snapshot = firestore.Collection("archive").GetSnapshotAsync()
        return snapshot.Documents |> Seq.map toEntry |> Seq.toList |> build
    }

// The archive does not change once its text has been read, and loading it reads
// thousands of documents.
let maxAge archive =
    if archive.IsComplete then TimeSpan.FromDays 1.0 else TimeSpan.FromMinutes 15.0
