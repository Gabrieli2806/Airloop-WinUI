using System.Security.Cryptography;
using System.Text;
using Windows.Security.Credentials;

namespace DysonControl.Windows.Services;

/// <summary>Turns what the cloud or the device sticker gives into the MQTT password.</summary>
public static class DysonCredentials
{
    /// <summary>
    /// The manifest's LocalCredentials is AES-256-CBC with a fixed key
    /// (bytes 1..32) and a zero IV. Inside is JSON whose apPasswordHash is
    /// the MQTT password; the serial is the username.
    /// </summary>
    public static string DecryptLocalCredentials(string localCredentials)
    {
        var key = new byte[32];
        for (int i = 0; i < key.Length; i++)
            key[i] = (byte)(i + 1);

        using var aes = Aes.Create();
        aes.Key = key;
        var plain = aes.DecryptCbc(Convert.FromBase64String(localCredentials), new byte[16], PaddingMode.None);

        // Dyson's padding byte says how many bytes to drop, like PKCS7, but
        // it is not always valid PKCS7, so it is stripped by hand.
        int pad = plain.Length > 0 ? plain[^1] : 0;
        int length = pad is > 0 and <= 16 ? plain.Length - pad : plain.Length;
        var json = Encoding.UTF8.GetString(plain, 0, length);

        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.GetProperty("apPasswordHash").GetString()
            ?? throw new InvalidDataException("The device credentials had no password.");
    }

    /// <summary>
    /// For devices set up from the sticker: the MQTT password is the base64
    /// SHA-512 of the Wi-Fi password printed under the machine.
    /// </summary>
    public static string FromStickerPassword(string wifiPassword) =>
        Convert.ToBase64String(SHA512.HashData(Encoding.UTF8.GetBytes(wifiPassword.Trim())));

    /// <summary>
    /// Reads serial and product type from the sticker's Wi-Fi name, for
    /// example "DYSON-AB1-EU-HJA1234A-438K" gives "AB1-EU-HJA1234A" and "438K".
    /// </summary>
    public static bool TryParseStickerSsid(string ssid, out string serial, out string productType)
    {
        serial = productType = "";
        var value = ssid.Trim();
        if (value.StartsWith("DYSON-", StringComparison.OrdinalIgnoreCase))
            value = value[6..];

        int dash = value.LastIndexOf('-');
        if (dash <= 0 || dash == value.Length - 1)
            return false;

        serial = value[..dash].ToUpperInvariant();
        productType = value[(dash + 1)..].ToUpperInvariant();
        return serial.Length >= 8;
    }
}

/// <summary>
/// MQTT passwords go in the Windows credential locker, which encrypts them
/// for this user, rather than in the plain settings file.
/// </summary>
public static class CredentialStore
{
    private const string Resource = "DysonControl.Device";
    private const string AccountResource = "DysonControl.Account";

    /// <summary>The Dyson account token, so cloud access works without signing in each time.</summary>
    public static void SaveAccountToken(string token)
    {
        RemoveAccountToken();
        new PasswordVault().Add(new PasswordCredential(AccountResource, "token", token));
    }

    public static string? GetAccountToken()
    {
        try
        {
            var credential = new PasswordVault().Retrieve(AccountResource, "token");
            credential.RetrievePassword();
            return credential.Password;
        }
        catch
        {
            return null;
        }
    }

    public static void RemoveAccountToken()
    {
        try
        {
            var vault = new PasswordVault();
            vault.Remove(vault.Retrieve(AccountResource, "token"));
        }
        catch
        {
        }
    }

    public static void Save(string serial, string password)
    {
        var vault = new PasswordVault();
        Remove(serial);
        vault.Add(new PasswordCredential(Resource, serial, password));
    }

    public static string? Get(string serial)
    {
        try
        {
            var credential = new PasswordVault().Retrieve(Resource, serial);
            credential.RetrievePassword();
            return credential.Password;
        }
        catch
        {
            return null;
        }
    }

    public static void Remove(string serial)
    {
        try
        {
            var vault = new PasswordVault();
            vault.Remove(vault.Retrieve(Resource, serial));
        }
        catch
        {
        }
    }
}
