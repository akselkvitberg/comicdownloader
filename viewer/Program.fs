module comicviewer.Program

open System
open System.IO
open System.Threading.Tasks
open Giraffe.ViewEngine
open Google.Cloud.Firestore
open Google.Cloud.Logging.Console
open Google.Cloud.Storage.V1
open Microsoft.AspNetCore.Builder
open Microsoft.AspNetCore.Http
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Hosting
open Microsoft.Extensions.Logging
open Cache

// Login is handled in front of the app: Identity-Aware Proxy only lets through the
// account set in infra/viewer.tf, and Cloud Run rejects every other caller.

let private page status view =
    Results.Content(RenderView.AsString.htmlDocument view, "text/html; charset=utf-8", statusCode = Nullable status)

let private queryValue (context: HttpContext) name =
    match context.Request.Query.TryGetValue name with
    | true, values -> (string values).Trim()
    | _ -> ""

// The same address answers with a whole page, or only the part of it that htmx asks for.
let private respond (context: HttpContext) whole results nextPage =
    context.Response.Headers.Vary <- "HX-Request, HX-History-Restore-Request, HX-Target"
    let has (name: string) = context.Request.Headers.ContainsKey name

    if has "HX-Request" && not (has "HX-History-Restore-Request") then
        let nodes: XmlNode list =
            if string context.Request.Headers["HX-Target"] = "results" then results () else nextPage ()

        Results.Content(RenderView.AsString.htmlNodes nodes, "text/html; charset=utf-8")
    else
        page 200 (whole ())

let private numberOr fallback text =
    match Int32.TryParse(text: string) with
    | true, value when value >= 1 && value <= 100000 -> value
    | _ -> fallback

let private ofComic slug (strips: Catalog.Strip list) =
    strips |> List.filter (fun strip -> slug = "" || strip.Slug = slug)

let private calendar (store: Cache<Catalog.Catalog>) (context: HttpContext) =
    task {
        let! catalog = store.Get()
        let comic = queryValue context "comic"
        let strips = ofComic comic catalog.Strips

        let month =
            Calendar.tryParseMonth (queryValue context "month")
            |> Option.orElse (Calendar.months strips |> List.tryHead)
            |> Option.defaultValue (Calendar.monthOf (DateOnly.FromDateTime DateTime.UtcNow))

        return page 200 (Views.calendar catalog comic month strips)
    }

let private feed (store: Cache<Catalog.Catalog>) (context: HttpContext) =
    task {
        let! catalog = store.Get()

        let filter: Views.Filter = {
            Comic = queryValue context "comic"
            Query = queryValue context "q"
            Until = Calendar.tryParseDay (queryValue context "date")
        }

        let number = queryValue context "page" |> numberOr 1

        let matching = catalog.Strips |> ofComic filter.Comic |> Search.search (fun strip -> strip.SearchText) filter.Query

        return
            respond
                context
                (fun () -> Views.feed catalog filter number matching)
                (fun () -> Views.results filter number matching)
                (fun () -> Views.nextPage filter number matching)
    }

let private strip (store: Cache<Catalog.Catalog>) (id: string) =
    task {
        let! catalog = store.Get()

        match Map.tryFind id catalog.StripsById with
        | None -> return page 404 Views.notFound
        | Some item ->
            let siblings = catalog.Strips |> List.filter (fun other -> other.Slug = item.Slug)
            let index = siblings |> List.findIndex (fun other -> other.Id = item.Id)
            return page 200 (Views.strip item (List.tryItem (index + 1) siblings) (List.tryItem (index - 1) siblings))
    }

let private image (store: Cache<Catalog.Catalog>) (storage: StorageClient) (bucket: string) (id: string) (context: HttpContext) =
    task {
        let! catalog = store.Get()

        match Map.tryFind id catalog.ImagesById with
        | None -> return Results.NotFound()
        | Some image ->
            // Objects are named by their content, so an image never changes.
            context.Response.Headers.CacheControl <- "private, max-age=31536000, immutable"

            return
                Results.Stream(
                    (fun output -> storage.DownloadObjectAsync(bucket, image.ObjectName, output, cancellationToken = context.RequestAborted) :> Task),
                    image.ContentType
                )
    }

// Runs the action with the series and its strips, or answers that there is no such page.
let private withSeries (store: Cache<Archive.Archive>) key action =
    task {
        match Archive.series |> List.tryFind (fun series -> series.Key = key) with
        | None -> return page 404 Views.notFound
        | Some series ->
            let! archive = store.Get()
            let items = archive.Items |> Map.tryFind key |> Option.defaultValue [||]
            return action series archive items
    }

let private archive store key (context: HttpContext) =
    withSeries store key (fun series archive items ->
        let query = queryValue context "q"
        let from = queryValue context "from" |> numberOr 1
        let found = items |> Array.toList |> Search.search (fun item -> item.SearchText) query

        respond
            context
            (fun () -> Views.archive series archive.IsComplete items.Length query from found)
            (fun () -> Views.archiveResults series query from found)
            (fun () -> Views.archivePage series query from found))

let private archiveItem store key number =
    withSeries store key (fun series _ items ->
        match Array.tryItem (number - 1) items with
        | Some item -> page 200 (Views.archiveItem series item items.Length)
        | None -> page 404 Views.notFound)

let private randomArchiveItem store key (context: HttpContext) =
    withSeries store key (fun series _ items ->
        context.Response.Headers.CacheControl <- "no-store"

        if Array.isEmpty items then
            page 404 Views.notFound
        else
            Results.Redirect $"/archive/{series.Key}/{Random.Shared.Next items.Length + 1}")

// The type stored with the archive images says nothing, so it is read from the image.
let private imageType (bytes: byte array) =
    let startsWith (signature: byte array) = bytes.AsSpan().StartsWith(ReadOnlySpan signature)

    if startsWith [| 0xFFuy; 0xD8uy |] then "image/jpeg"
    elif startsWith [| 0x89uy; 0x50uy; 0x4Euy; 0x47uy |] then "image/png"
    elif startsWith "GIF"B then "image/gif"
    else "application/octet-stream"

let private archiveImage (store: Cache<Archive.Archive>) (storage: StorageClient) (bucket: string) name (context: HttpContext) =
    task {
        let! archive = store.Get()

        if not (Set.contains name archive.ObjectNames) then
            return Results.NotFound()
        else
            use buffer = new MemoryStream()
            let! _ = storage.DownloadObjectAsync(bucket, name, buffer, cancellationToken = context.RequestAborted)
            let bytes = buffer.ToArray()
            // An archive image could be replaced under the same name, unlike the others.
            context.Response.Headers.CacheControl <- "private, max-age=604800"
            return Results.Bytes(bytes, imageType bytes)
    }

[<EntryPoint>]
let main args =
    let builder = WebApplication.CreateBuilder(args)

    let require name =
        match builder.Configuration[name] with
        | null
        | "" -> invalidOp $"Missing configuration setting: {name}"
        | value -> value

    let projectId = require "GCP_PROJECT_ID"
    let bucket = require "GCS_BUCKET_NAME"
    // Without it the archive pages are empty, since nothing is indexed either.
    let archiveBucket = builder.Configuration["CALVIN_HOBBES_SOURCE_BUCKET"] |> Option.ofObj |> Option.defaultValue ""

    if builder.Environment.IsProduction() then
        builder.Logging.ClearProviders().AddGoogleCloudConsole(fun options -> options.TraceGoogleCloudProjectId <- projectId)
        |> ignore

    // Uses a local stand-in for the bucket when STORAGE_EMULATOR_HOST is set.
    builder.Services.AddSingleton<StorageClient>(fun _ ->
        StorageClientBuilder(EmulatorDetection = Google.Api.Gax.EmulatorDetection.EmulatorOrProduction).Build())
    |> ignore

    builder.Services.AddSingleton<FirestoreDb>(fun _ -> FirestoreDb.Create projectId) |> ignore

    builder.Services.AddSingleton<Cache<Catalog.Catalog>>(fun (services: IServiceProvider) ->
        let storage = services.GetRequiredService<StorageClient>()
        Cache((fun () -> Catalog.load storage bucket services.GetRequiredService<FirestoreDb>), Catalog.maxAge))
    |> ignore

    builder.Services.AddSingleton<Cache<Archive.Archive>>(fun (services: IServiceProvider) ->
        let firestore = services.GetRequiredService<FirestoreDb>()
        Cache((fun () -> Archive.load firestore), Archive.maxAge))
    |> ignore

    let app = builder.Build()

    app.Use(fun (context: HttpContext) (next: RequestDelegate) ->
        let headers = context.Response.Headers
        headers.ContentSecurityPolicy <- "default-src 'self'; frame-ancestors 'none'; base-uri 'none'; form-action 'self'"
        headers.XContentTypeOptions <- "nosniff"
        headers["Referrer-Policy"] <- "same-origin"
        next.Invoke context)
    |> ignore

    app.UseStaticFiles() |> ignore

    app.MapGet("/", Func<HttpContext, Cache<Catalog.Catalog>, Task<IResult>>(fun context store -> feed store context)) |> ignore

    app.MapGet("/calendar", Func<HttpContext, Cache<Catalog.Catalog>, Task<IResult>>(fun context store -> calendar store context)) |> ignore

    app.MapGet("/strip/{id}", Func<string, Cache<Catalog.Catalog>, Task<IResult>>(fun id store -> strip store id)) |> ignore

    app.MapGet(
        "/image/{id}",
        Func<string, HttpContext, Cache<Catalog.Catalog>, StorageClient, Task<IResult>>(fun id context store storage ->
            image store storage bucket id context)
    )
    |> ignore

    app.MapGet(
        "/archive/{key}",
        Func<string, HttpContext, Cache<Archive.Archive>, Task<IResult>>(fun key context store -> archive store key context)
    )
    |> ignore

    app.MapGet(
        "/archive/{key}/random",
        Func<string, HttpContext, Cache<Archive.Archive>, Task<IResult>>(fun key context store -> randomArchiveItem store key context)
    )
    |> ignore

    app.MapGet(
        "/archive/{key}/{number:int}",
        Func<string, int, Cache<Archive.Archive>, Task<IResult>>(fun key number store -> archiveItem store key number)
    )
    |> ignore

    app.MapGet(
        "/archive-image/{name}",
        Func<string, HttpContext, Cache<Archive.Archive>, StorageClient, Task<IResult>>(fun name context store storage ->
            archiveImage store storage archiveBucket name context)
    )
    |> ignore

    app.Run()
    0
