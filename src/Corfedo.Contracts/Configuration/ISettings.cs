namespace Corfedo.Contracts.Configuration;

/// <summary>An options type bound from one configuration section, which the type names, and validated after binding.</summary>
public interface ISettings
{
    /// <summary>The configuration section the type binds, such as <c>Search:Reads</c>.</summary>
    static abstract string Section { get; }

    /// <summary>Throws <see cref="InvalidOperationException"/> when a bound value is outside its supported bounds.</summary>
    void Validate();
}
