# NoCall .NET SDK

Official .NET client for the [NoCall API](https://nocall.io): phone number lookup, who is calling, spam call and SMS scam checks, for phone numbers from every country.

> **Status: beta.** Install it from this repository; it is not in a package registry yet.

## Install

.NET 8 or newer. No dependencies.

```bash
git clone https://github.com/NoCall-App/nocall-dotnet
dotnet add YourProject.csproj reference nocall-dotnet/src/NoCall/NoCall.csproj
```

## Use

Create an API key in [your NoCall account](https://nocall.io/en/account#api) and set it as `NOCALL_API_KEY` on your server. Never put it in an app, a web page or a repository.

```csharp
using NoCall;

using var nocall = new NoCallClient(); // reads NOCALL_API_KEY

var response = await nocall.WhoCallsAsync("+12025550123", "US");
Console.WriteLine(response.Result.GetProperty("risk"));
Console.WriteLine(response.Meta);
```

Every tool of the API works the same way: pass its name and its input.

```csharp
await nocall.CallAsync("sms-check", new { message = "Your parcel is held. Pay at https://example.invalid", language = "en", country = "GB" });
await nocall.CallAsync("link-check", new { url = "https://example.com/login", country = "US" });
await nocall.BulkAsync("phone-risk", [new BulkInput("+12025550123"), new BulkInput("+34600111222")]);
await nocall.AccountAsync(); // credits left, free
```

The [API reference](https://github.com/NoCall-App/nocall-docs/blob/main/docs/api/api.md) lists all the tools, their input and their result. Missing data does not prove that a number is safe.

## Errors

```csharp
try
{
    await nocall.WhoCallsAsync("123");
}
catch (NoCallException error)
{
    Console.Error.WriteLine($"{error.Status} {error.Code} {error.Message} {error.RequestId}");
}
```

## Credits and retries

A lookup costs 1 credit. Invalid input and errors are free.

Network problems, server errors and short waits asked by the API are retried, 2 times at most. Each lookup carries one idempotency key and every retry reuses it, so it is not charged twice. An exhausted quota is never retried.

Change the timeout, the retries or the address with `new NoCallClient(apiKey, baseUrl, timeout, maxRetries)`.

## Links

- Guides and API reference: [NoCall-App/nocall-docs](https://github.com/NoCall-App/nocall-docs)
- OpenAPI: [api.nocall.io/v2/openapi.json](https://api.nocall.io/v2/openapi.json)
- Support: [support@nocall.io](mailto:support@nocall.io)

## License

[MIT](LICENSE) © Byteguard Sociedad Limitada
