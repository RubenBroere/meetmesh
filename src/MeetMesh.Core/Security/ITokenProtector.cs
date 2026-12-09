using Microsoft.AspNetCore.DataProtection;

namespace MeetMesh.Core.Security;

public interface ITokenProtector
{
    string Protect(string plaintext);
    string Unprotect(string ciphertext);
}

public sealed class DataProtectionTokenProtector(IDataProtectionProvider provider) : ITokenProtector
{
    private readonly IDataProtector _protector = provider.CreateProtector("MeetMesh.Tokens.v1");

    public string Protect(string plaintext)
    {
        ArgumentException.ThrowIfNullOrEmpty(plaintext);
        return _protector.Protect(plaintext);
    }

    public string Unprotect(string ciphertext)
    {
        ArgumentException.ThrowIfNullOrEmpty(ciphertext);
        return _protector.Unprotect(ciphertext);
    }
}
