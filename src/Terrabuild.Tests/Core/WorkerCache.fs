module Terrabuild.Tests.Core.WorkerCacheTests

open System
open System.Net
open System.Net.Http
open System.IO
open System.Threading
open NUnit.Framework

[<Test>]
let ``Only VM transports can receive blobs`` () =
    Assert.That((WorkerCache.endpoint null).IsNone, Is.True)
    for url in [ ""; "https://example.org"; "http://192.0.2.1:3128@evil.com"; "http://127.0.0.1:3128/path" ] do
        Assert.That(WorkerCache.endpoint url, Is.EqualTo(None: string option))
    for url in ["http://127.0.0.1:3128"; "http://192.0.2.1:3128"] do
        Assert.That((WorkerCache.endpoint url).IsSome, Is.True)

type private Handler(handle) =
    inherit HttpMessageHandler()
    override _.Send(request, _) = handle request
    override _.SendAsync(request, _) = System.Threading.Tasks.Task.FromResult(handle request)

[<Test>]
let ``Blob transfers verify digest and signed size and omit credentials`` () =
    let root = Directory.CreateTempSubdirectory()
    let bytes = "ciphertext"B
    let digest = Convert.ToHexStringLower(Security.Cryptography.SHA256.HashData(bytes))
    let url = "http://127.0.0.1:3128/terrabuild/v1/blobs/"
    let mutable body = bytes
    let mutable status = HttpStatusCode.OK
    let mutable writes = 0
    use client = new HttpClient(new Handler(fun request ->
        Assert.That(request.RequestUri |> nonNull |> string, Is.EqualTo(url + digest))
        Assert.That(request.Headers.Authorization, Is.Null)
        if request.Method = HttpMethod.Put then
            writes <- writes + 1
            Assert.That(((nonNull request.Content).ReadAsByteArrayAsync().Result = bytes), Is.True)
        new HttpResponseMessage(status, Content = new ByteArrayContent(body))))
    let read () = WorkerCache.read client url CancellationToken.None digest (int64 bytes.Length) (Path.Combine(root.FullName, Path.GetRandomFileName()))
    try
        Assert.That(read(), Is.True)
        body <- Array.zeroCreate bytes.Length
        Assert.That(read(), Is.False)
        body <- Array.zeroCreate (bytes.Length+1)
        Assert.That(read(), Is.False)
        status <- HttpStatusCode.NotFound
        body <- bytes
        Assert.That(read(), Is.False)
        status <- HttpStatusCode.NoContent
        let path = Path.Combine(root.FullName,"source")
        File.WriteAllBytes(path,bytes)
        Assert.That(WorkerCache.write client url CancellationToken.None digest path, Is.True)
        File.WriteAllBytes(path,Array.zeroCreate bytes.Length)
        Assert.That(WorkerCache.write client url CancellationToken.None digest path, Is.False)
        Assert.That(writes, Is.EqualTo(1))
    finally root.Delete(true)
