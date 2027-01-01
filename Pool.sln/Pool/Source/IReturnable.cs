namespace FastCSharp.Pool;

internal interface IReturnable<T>
where T : class, IDisposable
{
    /// <summary>
    /// Takes the individual back, to be lent again or closed.
    /// </summary>
    Task ReturnAsync(Individual<T> individual);
}
