module comicviewer.Program

open System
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

// Login is handled in front of the app: Identity-Aware Proxy only lets through the
// account set in infra/viewer.tf, and Cloud Run rejects every other caller.

let private page status view =
    Results.Content(RenderView.AsString.htmlDocument view, "text/html; charset=utf-8", statusCode = Nullable status)

let private queryValue (context: HttpContext) name =
    match context.Request.Query.TryGetValue name with
    | true, values -> (string values).Trim()
    | _ -> ""

let private ofComic slug (strips: Catalog.Strip list) =
    strips |> List.filter (fun strip -> slug = "" || strip.Slug = slug)

let private calendar (store: Catalog.Store) (context: HttpContext) =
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

let private feed (store: Catalog.Store) (context: HttpContext) =
    task {
        let! catalog = store.Get()

        let filter: Views.Filter = {
            Comic = queryValue context "comic"
            Query = queryValue context "q"
            Until = Calendar.tryParseDay (queryValue context "date")
        }

        let number =
            match Int32.TryParse(queryValue context "page") with
            | true, value when value >= 1 && value <= 100000 -> value
            | _ -> 1

        let matching = catalog.Strips |> ofComic filter.Comic |> Search.search filter.Query

        // The same address answers with a whole page or only the part htmx asks for.
        context.Response.Headers.Vary <- "HX-Request, HX-History-Restore-Request, HX-Target"
        let has (name: string) = context.Request.Headers.ContainsKey name

        if has "HX-Request" && not (has "HX-History-Restore-Request") then
            let nodes =
                if has "HX-Target" && string context.Request.Headers["HX-Target"] = "results" then
                    Views.results filter number matching
                else
                    Views.nextPage filter number matching

            return Results.Content(RenderView.AsString.htmlNodes nodes, "text/html; charset=utf-8")
        else
            return page 200 (Views.feed catalog filter number matching)
    }

let private strip (store: Catalog.Store) (id: string) =
    task {
        let! catalog = store.Get()

        match Map.tryFind id catalog.StripsById with
        | None -> return page 404 Views.notFound
        | Some item ->
            let siblings = catalog.Strips |> List.filter (fun other -> other.Slug = item.Slug)
            let index = siblings |> List.findIndex (fun other -> other.Id = item.Id)
            return page 200 (Views.strip item (List.tryItem (index + 1) siblings) (List.tryItem (index - 1) siblings))
    }

let private image (store: Catalog.Store) (storage: StorageClient) (bucket: string) (id: string) (context: HttpContext) =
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

    if builder.Environment.IsProduction() then
        builder.Logging.ClearProviders().AddGoogleCloudConsole(fun options -> options.TraceGoogleCloudProjectId <- projectId)
        |> ignore

    // Uses a local stand-in for the bucket when STORAGE_EMULATOR_HOST is set.
    builder.Services.AddSingleton<StorageClient>(fun _ ->
        StorageClientBuilder(EmulatorDetection = Google.Api.Gax.EmulatorDetection.EmulatorOrProduction).Build())
    |> ignore

    builder.Services.AddSingleton<Catalog.Store>(fun _ -> Catalog.Store(FirestoreDb.Create projectId)) |> ignore

    let app = builder.Build()

    app.Use(fun (context: HttpContext) (next: RequestDelegate) ->
        let headers = context.Response.Headers
        headers.ContentSecurityPolicy <- "default-src 'self'; frame-ancestors 'none'; base-uri 'none'; form-action 'self'"
        headers.XContentTypeOptions <- "nosniff"
        headers["Referrer-Policy"] <- "same-origin"
        next.Invoke context)
    |> ignore

    app.UseStaticFiles() |> ignore

    app.MapGet("/", Func<HttpContext, Catalog.Store, Task<IResult>>(fun context store -> feed store context)) |> ignore

    app.MapGet("/calendar", Func<HttpContext, Catalog.Store, Task<IResult>>(fun context store -> calendar store context)) |> ignore

    app.MapGet("/strip/{id}", Func<string, Catalog.Store, Task<IResult>>(fun id store -> strip store id)) |> ignore

    app.MapGet(
        "/image/{id}",
        Func<string, HttpContext, Catalog.Store, StorageClient, Task<IResult>>(fun id context store storage ->
            image store storage bucket id context)
    )
    |> ignore

    app.Run()
    0
