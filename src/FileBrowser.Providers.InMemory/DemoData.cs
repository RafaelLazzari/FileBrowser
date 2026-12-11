namespace FileBrowser.Providers.InMemory;

/// <summary>Gera dados fictícios determinísticos para o spike de UI e testes de desempenho.</summary>
public static class DemoData
{
    public const string LargeFolderContainer = "demo-50k";
    public const string HierarchyContainer = "demo-hierarquia";
    public const string EmptyContainer = "demo-vazio";

    private static readonly string[] StorageClasses = ["STANDARD", "STANDARD", "STANDARD", "STANDARD_IA", "GLACIER"];
    private static readonly string[] Extensions = ["pdf", "jpg", "png", "csv", "json", "zip", "log", "txt"];

    public static InMemoryStorageProvider CreateProvider(int largeFolderFiles = 50_000)
    {
        var provider = new InMemoryStorageProvider();
        var random = new Random(42);
        var baseDate = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);

        // 1) Uma pasta com muitos arquivos: valida virtualização e carga em páginas.
        for (var i = 1; i <= largeFolderFiles; i++)
        {
            Seed(provider, random, baseDate, LargeFolderContainer, $"arquivos/arquivo-{i:D6}.{Pick(random, Extensions)}");
        }

        for (var i = 1; i <= 20; i++)
        {
            Seed(provider, random, baseDate, LargeFolderContainer, $"leia-me-{i:D2}.txt");
        }

        // 2) Hierarquia profunda: 10 × 10 × 10 pastas, 20 arquivos em cada nível (~22 mil objetos).
        SeedTree(provider, random, baseDate, prefix: string.Empty, depth: 0);

        // 3) Container vazio.
        provider.CreateContainerAsync(EmptyContainer).GetAwaiter().GetResult();
        return provider;
    }

    private static void SeedTree(InMemoryStorageProvider provider, Random random, DateTimeOffset baseDate, string prefix, int depth)
    {
        for (var f = 1; f <= 20; f++)
        {
            Seed(provider, random, baseDate, HierarchyContainer, $"{prefix}documento-{f:D2}.{Pick(random, Extensions)}");
        }

        if (depth == 3)
        {
            return;
        }

        for (var d = 1; d <= 10; d++)
        {
            SeedTree(provider, random, baseDate, $"{prefix}pasta-{depth + 1}-{d:D2}/", depth + 1);
        }
    }

    private static void Seed(InMemoryStorageProvider provider, Random random, DateTimeOffset baseDate, string container, string key)
    {
        var size = (long)Math.Pow(10, 2 + (random.NextDouble() * 7)); // 100 B .. 1 GB, distribuição logarítmica
        var modified = baseDate.AddMinutes(-random.Next(0, 60 * 24 * 365));
        provider.Seed(container, key, size, modified, Pick(random, StorageClasses));
    }

    private static string Pick(Random random, string[] values) => values[random.Next(values.Length)];
}
