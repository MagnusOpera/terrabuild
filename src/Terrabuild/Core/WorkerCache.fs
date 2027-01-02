module internal WorkerCache

open System
open System.IO
open System.Net.Http
open System.Security.Cryptography
open System.Threading

// Only the two VM-private transports. Never forward Insights credentials,
// signed URLs, plaintext, or repository identifiers to the worker.
let endpoint (address: string | null) =
    match address with
    | "http://127.0.0.1:3128" | "http://192.0.2.1:3128" ->
        Some (nonNull address + "/terrabuild/v1/blobs/")
    | _ -> None

let private client =
    new HttpClient(new HttpClientHandler(AllowAutoRedirect = false, UseCookies = false, UseProxy = false))

let private attempt action =
    match Environment.GetEnvironmentVariable("TERRABUILD_WORKER_CACHE") |> endpoint with
    | Some url ->
        try
            use timer = new CancellationTokenSource(TimeSpan.FromSeconds(10.))
            action client url timer.Token
        with
        | :? IOException | :? UnauthorizedAccessException | :? HttpRequestException | :? OperationCanceledException -> false
    | None -> false

let read (http: HttpClient) (url: string) (token: CancellationToken) (digest: string) size path =
    use request = new HttpRequestMessage(HttpMethod.Get, url + digest)
    use response = http.Send(request, HttpCompletionOption.ResponseHeadersRead, token)
    if response.StatusCode <> Net.HttpStatusCode.OK || response.Content.Headers.ContentLength <> Nullable size then false
    else
        use stream = response.Content.ReadAsStream(token)
        use output = File.Open(path, FileMode.CreateNew)
        use hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256)
        let buffer = Array.zeroCreate<byte> 65536
        let mutable remaining = size
        while remaining > 0L do
            let count = stream.ReadAsync(buffer, 0, int (min remaining (int64 buffer.Length)), token).GetAwaiter().GetResult()
            if count = 0 then raise (EndOfStreamException())
            hash.AppendData(buffer, 0, count)
            output.Write(buffer, 0, count)
            remaining <- remaining - int64 count
        Convert.ToHexStringLower(hash.GetHashAndReset()) = digest

let tryRead digest size path =
    attempt (fun http url token -> read http url token digest size path)

let write (http: HttpClient) (url: string) token (digest: string) path =
    use request = new HttpRequestMessage(HttpMethod.Put, url + digest)
    use input = File.OpenRead(path)
    // Send from the validated handle even if the source path is replaced.
    if Convert.ToHexStringLower(SHA256.HashData(input)) <> digest then false
    else
        input.Position <- 0L
        request.Content <- new StreamContent(input)
        use response = http.Send(request, HttpCompletionOption.ResponseHeadersRead, token)
        response.IsSuccessStatusCode

let populate digest path =
    attempt (fun http url token -> write http url token digest path) |> ignore
