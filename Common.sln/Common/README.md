# Common
Library containing functions common to other FastCSharp libraries.  

In the future this package may get broken in to several smaller narrow scoped packages.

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
