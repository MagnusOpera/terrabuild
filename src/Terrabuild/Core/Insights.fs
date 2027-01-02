module Insights

open System
open System.Diagnostics
open System.IO
open System.Net
open System.Net.Http
open System.Text
open System.Text.Json
open System.Security.Cryptography
open Errors

type internal Credential = { Token: string; ExpiresAt: DateTimeOffset }

let private sessionAccount (origin: Uri) =
    "insights-session/" + CredentialStore.identifier origin.AbsoluteUri

let private readCredential (store: CredentialStore.Store) origin =
    store.Read (sessionAccount origin) |> Option.map CredentialStore.deserialize<Credential>

let private preferencePath (origin: Uri) =
    Path.Combine(Cache.createTerrabuildProfile(), "insights-preferences", CredentialStore.identifier origin.AbsoluteUri)

let private lockSession origin =
    let preference = preferencePath origin
    Directory.CreateDirectory(Path.GetDirectoryName(preference) |> nonNull) |> ignore
    ExclusiveFileLock.acquire "Insights session" (preference + ".lock")

let internal session origin =
    if CredentialStore.isCi () then None
    else
        match readCredential (CredentialStore.desktop ()) origin with
        | None when File.Exists(preferencePath origin) ->
            raiseInvalidArg "Insights sign-in is unavailable. Run terrabuild insights login again."
        | credential -> credential

let private openBrowser (url: string) =
    match Uri.TryCreate(url, UriKind.Absolute) with
    | true, NonNull uri when uri.Scheme = "https" || (uri.Scheme = "http" && uri.IsLoopback) ->
        try Process.Start(ProcessStartInfo(uri.AbsoluteUri, UseShellExecute = true)) |> ignore
        with _ -> ()
    | _ -> raiseApiError "Insights returned an invalid browser URL."

let internal client () =
    let handler = new HttpClientHandler(AllowAutoRedirect = false, UseCookies = false)
    new HttpClient(handler, Timeout = TimeSpan.FromSeconds(90.0))

let internal request (http: HttpClient) (origin: Uri) (method: HttpMethod) (path: string) (token: string option) (body: string option) =
    // Exchange only issues a short-lived access token. Never replay mutations
    // or retry a response from the API (including authentication failures).
    let exchange = method = HttpMethod.Post && path = "/terrabuild/v2/auth/exchange"
    let rec send retries =
        use message = new HttpRequestMessage(method, Uri(origin, path))
        token |> Option.iter (fun value -> message.Headers.Authorization <- Headers.AuthenticationHeaderValue("Bearer", value))
        body |> Option.iter (fun value -> message.Content <- new StringContent(value, Encoding.UTF8, "application/json"))
        try http.Send(message)
        with
        | :? HttpRequestException as error ->
            let transient =
                match error.HttpRequestError with
                | HttpRequestError.NameResolutionError
                | HttpRequestError.ConnectionError
                | HttpRequestError.ResponseEnded -> true
                // Linux can wrap a reset in IOException with category Unknown.
                | HttpRequestError.Unknown ->
                    match error.GetBaseException() with
                    | :? Sockets.SocketException as socket -> socket.SocketErrorCode = Sockets.SocketError.ConnectionReset
                    | _ -> false
                | HttpRequestError.ProxyTunnelError ->
                    error.StatusCode = Nullable HttpStatusCode.BadGateway ||
                    error.StatusCode = Nullable HttpStatusCode.ServiceUnavailable ||
                    error.StatusCode = Nullable HttpStatusCode.GatewayTimeout
                | _ -> false
            if exchange && transient && retries < 2 then
                Threading.Thread.Sleep(500 * (retries + 1))
                send (retries + 1)
            else
                // Raw exception messages can contain request or proxy details.
                let status = if error.StatusCode.HasValue then $" HTTP {int error.StatusCode.Value}" else ""
                let cause =
                    match error.GetBaseException() with
                    | :? Sockets.SocketException as socket -> $" {socket.SocketErrorCode}"
                    | inner when not (obj.ReferenceEquals(inner,error)) -> $" {inner.GetType().Name}"
                    | _ -> ""
                raiseApiError $"Could not reach Insights at {origin.Authority} ({error.HttpRequestError}{status}{cause}, attempts {retries + 1})."
        | :? OperationCanceledException -> raiseApiError "The Insights request timed out. Try again."
    use response = send 0
    let content = response.Content.ReadAsStringAsync().GetAwaiter().GetResult()
    let json =
        match response.Content.Headers.ContentType with
        | NonNull contentType when contentType.MediaType = "application/json" && not (String.IsNullOrWhiteSpace(content)) -> content
        | _ -> "{}"
    use document = JsonDocument.Parse(json)
    let data = document.RootElement.Clone()
    response.StatusCode, response.IsSuccessStatusCode, data

let private tryString key (data: JsonElement) =
    match data.TryGetProperty(key: string) with
    | true, value when value.ValueKind = JsonValueKind.String -> value.GetString() |> Option.ofObj
    | _ -> None

let private requiredString key data =
    tryString key data |> Option.defaultWith (fun () -> raiseApiError "Insights returned an invalid response.")

let private requiredInt key (data: JsonElement) =
    match data.TryGetProperty(key: string) with
    | true, value when value.ValueKind = JsonValueKind.Number -> value.GetInt32()
    | _ -> raiseApiError "Insights returned an invalid response."

let internal fail status data =
    let message =
        tryString "title" data
        |> Option.defaultValue $"Insights request failed ({int status})."
    match status with
    | HttpStatusCode.Unauthorized
    | HttpStatusCode.Forbidden -> raise (TerrabuildException(message, ErrorArea.Auth))
    | _ -> raiseApiError message

let login noOpen =
    let origin = Api.Endpoint.origin ()
    use http = client ()
    let seed = RandomNumberGenerator.GetBytes(64)
    use temporary =
        try VaultCrypto.fromBundle seed
        finally CryptographicOperations.ZeroMemory(seed)
    let body = Json.Serialize {| client_id = "terrabuild"; public_key = VaultCrypto.encode temporary.WrappingPublic |} |> Some
    let status, ok, code = request http origin HttpMethod.Post "/api/auth/device/code" None body
    if not ok then fail status code
    let url = requiredString "verification_uri" code
    let userCode = requiredString "user_code" code
    eprintfn $"Open {url} and enter code {userCode}."
    if not noOpen then openBrowser (url + "?user_code=" + Uri.EscapeDataString(userCode))
    let body =
        Json.Serialize {| client_id = "terrabuild"; device_code = requiredString "device_code" code
                          grant_type = "urn:ietf:params:oauth:grant-type:device_code" |} |> Some
    let deadline = DateTimeOffset.UtcNow.AddSeconds(float (requiredInt "expires_in" code))
    let rec poll interval =
        if DateTimeOffset.UtcNow.AddSeconds(float interval) >= deadline then
            raiseExternalError "The Insights sign-in code expired. Run terrabuild insights login again."
        Threading.Thread.Sleep(TimeSpan.FromSeconds(float interval))
        let status, ok, data = request http origin HttpMethod.Post "/api/auth/device/token" None body
        if ok then
            { Token = requiredString "access_token" data
              ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(float (requiredInt "expires_in" data)) }, data
        else
            match tryString "error" data with
            | Some "authorization_pending" -> poll interval
            | Some "slow_down" -> poll (interval + 5)
            | Some "access_denied" -> raiseExternalError "Insights sign-in was denied."
            | _ when status = HttpStatusCode.TooManyRequests -> poll (interval + 5)
            | _ -> fail status data
    let credential, loginData = poll (max 1 (requiredInt "interval" code))
    let store = CredentialStore.desktop ()
    try
        use lease = lockSession origin
        let handoff = Json.Deserialize<AccountIdentity.Handoff>(loginData.GetProperty("handoff").GetRawText())
        let bundle = AccountIdentity.openHandoff origin userCode (requiredString "handoff_id" code) temporary handoff
        try store.Write (AccountIdentity.slot origin handoff.UserId handoff.KeyId) (VaultCrypto.encode bundle)
        finally CryptographicOperations.ZeroMemory(bundle)
        // Keep Insights selected if the keyring later loses or hides the session.
        File.WriteAllBytes(preferencePath origin, Array.empty)
        store.Write (sessionAccount origin) (Json.Serialize credential)
    with _ ->
        try request http origin HttpMethod.Delete "/api/cli/session" (Some credential.Token) None |> ignore
        with _ -> ()
        reraise()
    eprintfn "Signed in to Insights."

let logout () =
    let origin = Api.Endpoint.origin ()
    use lease = lockSession origin
    let store = CredentialStore.desktop ()
    match readCredential store origin with
    | None -> ()
    | Some credential ->
        use http = client ()
        let status, ok, data = request http origin HttpMethod.Delete "/api/cli/session" (Some credential.Token) None
        if not ok then fail status data
        store.Delete (sessionAccount origin)
    File.Delete(preferencePath origin)
