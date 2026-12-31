using System.Text.Json;
using FluentMediaGallery.Core;
using Windows.Security.Credentials;

namespace FluentMediaGallery.App;

internal static class NasWorkerPreferences
{
    private static string PathName => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "FluentMediaGallery","nas-workers.json");

    public static Dictionary<long,NasWorkerMapping> Load()
    {
        if (!File.Exists(PathName)) return new();
        return JsonSerializer.Deserialize<Dictionary<long,NasWorkerMapping>>(File.ReadAllText(PathName))
            ?? throw new InvalidDataException("Nieprawidłowa konfiguracja NAS.");
    }

    public static void Save(Dictionary<long,NasWorkerMapping> mappings)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(PathName)!);
        string temporary=PathName+"."+Guid.NewGuid().ToString("N")+".tmp";
        try
        {
            File.WriteAllText(temporary,JsonSerializer.Serialize(mappings,new JsonSerializerOptions{WriteIndented=true}));
            File.Move(temporary,PathName,true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    private static string Resource(long sourceId) => "FluentMediaGallery.NAS."+sourceId;
    public static string Token(long sourceId,NasWorkerMapping mapping)
    {
        var credential=new PasswordVault().Retrieve(Resource(sourceId),mapping.Key);
        credential.RetrievePassword();
        return credential.Password;
    }

    public static void SaveToken(long sourceId,NasWorkerMapping mapping,string token)
    {
        var vault=new PasswordVault();
        vault.Add(new PasswordCredential(Resource(sourceId),mapping.Key,token));
    }
}
