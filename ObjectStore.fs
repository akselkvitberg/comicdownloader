module ObjectStore

open System
open System.Globalization
open System.IO
open System.Text

let load container path (context: StorageContext.Context) =
    try
        use stream = new MemoryStream()
        context.StorageClient.DownloadObject(context.BucketName, StorageContext.objectName container path, stream)
        |> ignore
        stream.ToArray() |> Encoding.UTF8.GetString |> Some
    with ex when StorageContext.isNotFound ex ->
        None

let loadBinary bucketName objectName (context: StorageContext.Context) =
    try
        use stream = new MemoryStream()
        context.StorageClient.DownloadObject(bucketName, objectName, stream)
        |> ignore
        stream.ToArray() |> Some
    with ex when StorageContext.isNotFound ex ->
        None

let exists container path (context: StorageContext.Context) =
    try
        context.StorageClient.GetObject(context.BucketName, StorageContext.objectName container path) |> ignore
        true
    with ex when StorageContext.isNotFound ex ->
        false

let store container path contentType (data: byte array) (context: StorageContext.Context) =
    use stream = new MemoryStream(data)
    context.StorageClient.UploadObject(context.BucketName, StorageContext.objectName container path, contentType, stream)
    |> ignore
    true

// The custom metadata of an object in the app bucket, or None when there is no such object.
let loadMetadata objectName (context: StorageContext.Context) =
    try
        match context.StorageClient.GetObject(context.BucketName, objectName).Metadata with
        | null -> Some Map.empty
        | metadata -> metadata |> Seq.map (fun pair -> pair.Key, pair.Value) |> Map.ofSeq |> Some
    with ex when StorageContext.isNotFound ex ->
        None

let storeWithMetadata objectName contentType (metadata: Map<string, string>) (data: byte array) (context: StorageContext.Context) =
    let object =
        Google.Apis.Storage.v1.Data.Object(
            Bucket = context.BucketName,
            Name = objectName,
            ContentType = contentType,
            Metadata = (metadata |> Map.toSeq |> dict)
        )

    use stream = new MemoryStream(data)
    context.StorageClient.UploadObject(object, stream) |> ignore

let private comicKey = "comic"
let private captionKey = "caption"

// Only on imported images, which were stored long after they were published.
let private publishedKey = "published"

// GCS allows 8 KiB of custom metadata per object.
let private maxCaptionLength = 2000

// Keeps the comic's name and caption on the object, so everything known about an
// image is stored in the same write as the image itself.
let storeImage (comicName: string) hash contentType (caption: string option) (data: byte array) (context: StorageContext.Context) =
    let metadata = dict [
        comicKey, comicName

        match caption with
        | Some text when not (String.IsNullOrWhiteSpace text) ->
            captionKey, text.Substring(0, min maxCaptionLength text.Length)
        | _ -> ()
    ]

    let object =
        Google.Apis.Storage.v1.Data.Object(
            Bucket = context.BucketName,
            Name = StorageContext.objectName comicName hash,
            ContentType = contentType,
            Metadata = metadata
        )

    use stream = new MemoryStream(data)
    context.StorageClient.UploadObject(object, stream) |> ignore

type StoredImage = {
    Name: string
    ContentType: string
    CreatedAt: DateTimeOffset
    // When the comic came out, for images that were not stored right away.
    PublishedAt: DateTimeOffset option
    // None for images stored before these were kept.
    Comic: string option
    Caption: string option
}

// Lists the names of all objects in a bucket.
let listNames bucketName (context: StorageContext.Context) =
    context.StorageClient.ListObjects(bucketName)
    |> Seq.map (fun object -> object.Name)
    |> Seq.toList

// Lists the comic images in the bucket. The failure states next to them are JSON.
let listImages (context: StorageContext.Context) =
    let metadataValue key (object: Google.Apis.Storage.v1.Data.Object) =
        match object.Metadata with
        | null -> None
        | metadata ->
            match metadata.TryGetValue key with
            | true, value -> Some value
            | _ -> None

    context.StorageClient.ListObjects(context.BucketName)
    |> Seq.filter (fun object -> object.ContentType <> "application/json")
    |> Seq.map (fun object ->
        { Name = object.Name
          ContentType = object.ContentType
          CreatedAt = object.TimeCreatedDateTimeOffset.Value
          PublishedAt =
            metadataValue publishedKey object
            |> Option.map (fun value -> DateTimeOffset.Parse(value, CultureInfo.InvariantCulture))
          Comic = metadataValue comicKey object
          Caption = metadataValue captionKey object })
    |> Seq.toList
