# FastCSharp.Common
Exceptions that tell the subscribers and circuit breakers of FastCSharp what to do about a failure: try again later, wait for a resource, or reject the message for good.  

Most FastCSharp packages install it. Reference it directly only in code that throws these exceptions and uses none of them. Requires .NET 10, and has no dependencies.  

## Usage
```Console
dotnet add package FastCSharp.Common
```
Throw the exception that tells who is to blame, in the code called by the callback of a [subscriber](https://github.com/preira/FastCSharp/blob/main/RabbitSubscriber.sln/RabbitSubscriber/README.md):  
```csharp
using System.Net;
using System.Net.Http.Json;
using FastCSharp.Exceptions;

public record Order(int Id, decimal Total);

public class OrdersApi(HttpClient client)
{
    public async Task SendAsync(Order order, CancellationToken cancellationToken)
    {
        // The message will never be accepted: it is rejected for good.
        if (order.Total < 0) throw new InvalidMessageException($"The total of the order {order.Id} is negative");

        using var response = await client.PostAsJsonAsync("orders", order, cancellationToken);
        if (response.StatusCode == HttpStatusCode.TooManyRequests)
        {
            // The message isn't to blame: it returns to the queue, and the subscriber waits before receiving more.
            throw new ResourceUnavailableException("The orders API is busy") { RetryAfter = response.Headers.RetryAfter?.Delta };
        }
        // Any other failure counts towards the delivery limit of the message.
        response.EnsureSuccessStatusCode();
    }
}
```

## Exceptions
The type of the exception tells what to do about it.  

| Exception | Meaning |
|---|---|
| `IncorrectInitializationException` | The configuration, or the way that the library is being used, is incorrect |
| `ResourceUnavailableException` | A resource failed, and not the input: the same input may succeed later. The subscribers return the message to the queue without counting it as a failure. If `RetryAfter` is set, they wait that time before receiving more |
| `InvalidMessageException` | To be thrown when processing a message that will never be accepted. The subscribers reject it for good, and the circuit breakers ignore it |
| `PermanentFailureException` | Trying again is useless, until the configuration, the infrastructure or the input is changed |

## Cryptography
`Rnd.GetRandomDouble(precision)` returns a random number between 0 and 1, both inclusive, with that number of decimal places. It uses `System.Security.Cryptography.RandomNumberGenerator`.  

## Migrating to 2.0
* The namespace `FastCSharp.Criptography` is now `FastCSharp.Cryptography`.
* `DateTimeExtensions.Truncate` was removed, since no FastCSharp package uses it. To truncate a date to a `TimeSpan`, use `date.AddTicks(-(date.Ticks % resolution.Ticks))`.
* The exceptions can't be serialized. In .NET 10, reading them back no longer worked.
* .NET 10 is required.
