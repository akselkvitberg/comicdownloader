module comicdownloader.OneDrive


open System.Threading.Tasks
open Microsoft.Graph
open System.Net.Http
open System.Collections.Generic
open System.Text
open System.Text.Json.Nodes
open Azure.Core
open System
open System.IO
open Microsoft.Graph.Models
open Microsoft.Kiota.Abstractions
open Microsoft.Extensions.Logging

let client = new HttpClient();

type OneDriveSettings = {
    ClientId: string
    RefreshToken: string
}

let getAccessToken (logger: ILogger) settings =
    task {
        logger.LogInformation("Refreshing OneDrive access token")

        let formValues =
            [
                KeyValuePair<string, string>("client_id", settings.ClientId)
                KeyValuePair<string, string>("refresh_token", settings.RefreshToken)
                KeyValuePair<string, string>("redirect_uri", "http://localhost:8000")
                KeyValuePair<string, string>("grant_type", "refresh_token")
            ]

        use body = new FormUrlEncodedContent(formValues)
        let! result = client.PostAsync("https://login.microsoftonline.com/common/oauth2/v2.0/token", body)
        let! json = result.Content.ReadAsStringAsync()

        if not result.IsSuccessStatusCode then
            logger.LogError("OneDrive token refresh failed with status {StatusCode}", int result.StatusCode)
            return raise (InvalidOperationException($"OneDrive token refresh failed ({int result.StatusCode} {result.StatusCode}): {json}"))
        else
            let node = JsonNode.Parse(json);
            let refreshToken = node["refresh_token"].GetValue<string>()
            let accessToken = node["access_token"].GetValue<string>();

            logger.LogInformation("OneDrive access token refreshed successfully")

            return accessToken, refreshToken
    }

// Files are named by date, but a comic can publish several images on one date, in one
// run or across runs. Later images get a suffix: 2026.01.31.jpg, 2026.01.31_2.jpg, ...
// A file that already holds these bytes keeps its name, so that retrying a run whose
// Telegram send failed does not leave duplicates.
let chooseFileName (tryDownload: string -> Task<byte array option>) (fileName: string) (bytes: byte array) =
    let candidate number =
        if number = 1 then
            fileName
        else
            $"{Path.GetFileNameWithoutExtension fileName}_{number}{Path.GetExtension fileName}"

    let rec tryCandidate number =
        task {
            let name = candidate number
            let! existing = tryDownload name

            match existing with
            | Some content when content <> bytes -> return! tryCandidate (number + 1)
            | _ -> return name
        }

    tryCandidate 1

let uploadFile (logger: ILogger) (settings) folderName fileName (bytes:byte array) =
    match settings with
    | None ->
        logger.LogWarning("Skipping OneDrive upload for {FolderName}/{FileName} because no OneDrive settings were found", folderName, fileName)
        Task.FromResult(Error (exn("No settings")))
    | Some settings ->
        task {
            logger.LogInformation("Uploading {FileName} to OneDrive folder {FolderName}", fileName, folderName)

            let! accessToken, _ = getAccessToken logger settings

            let token = DelegatedTokenCredential.Create(fun _ _ -> AccessToken(accessToken, DateTimeOffset.Now.AddMinutes(1)))
            let client = new GraphServiceClient(token)

            try
                use ms = new MemoryStream(bytes)
                let totalLength = bytes.Length
                let! drive = client.Me.Drive.GetAsync()
                let driveId = drive.Id

                let! appRoot = client.Drives[driveId].Special["AppRoot"].GetAsync()

                let itemAt name = client.Drives[driveId].Items[appRoot.Id].ItemWithPath($"{folderName}/{name}")

                let tryDownload name =
                    task {
                        try
                            use! content = (itemAt name).Content.GetAsync()
                            use buffer = new MemoryStream()
                            do! content.CopyToAsync(buffer)
                            return Some(buffer.ToArray())
                        with :? ApiException as e when e.ResponseStatusCode = 404 ->
                            return None
                    }

                let! fileName = chooseFileName tryDownload fileName bytes

                if totalLength > 4 * 1024 * 1024 then
                    let request = (itemAt fileName).CreateUploadSession

                    let uploadSessionRequestBody = 
                        Drives.Item.Items.Item.CreateUploadSession.CreateUploadSessionPostRequestBody(
                            Item = DriveItemUploadableProperties(AdditionalData = dict [ "@microsoft.graph.conflictBehavior", box "replace"])
                        )

                    let! uploadSession = request.PostAsync(uploadSessionRequestBody)
                    
                    let maxSliceSize = 320 * 1024
                    let fileUploadTask = LargeFileUploadTask<DriveItem>(uploadSession, ms, maxSliceSize)

                    let! _ = fileUploadTask.UploadAsync()
                    logger.LogInformation("OneDrive upload completed for {FolderName}/{FileName}", folderName, fileName)
                    return (Ok "File uploaded")
                else
                    let! _ = (itemAt fileName).Content.PutAsync(ms)
                    logger.LogInformation("OneDrive upload completed for {FolderName}/{FileName}", folderName, fileName)
                    return (Ok "File uploaded")
            with
            | e -> 
                logger.LogError(e, "OneDrive upload failed for {FolderName}/{FileName}", folderName, fileName)
                return (Error e)
        }