using System.Globalization;

namespace FileBrowser.Presentation.Localization;

public sealed record LanguageOption(string Code, string Display)
{
    public override string ToString() => Display;
}

/// <summary>
/// Idioma da interface. O texto em pt-BR é a própria chave: o que não tem tradução aparece em português.
/// O idioma é escolhido antes de a janela ser criada (mudar exige reiniciar o aplicativo).
/// Escopo atual da tradução para inglês: menus, barras de ferramentas, abas e colunas da janela principal.
/// </summary>
public static class Localizer
{
    public const string Portuguese = "pt-BR";
    public const string English = "en";

    public static IReadOnlyList<LanguageOption> Languages { get; } =
    [
        new(Portuguese, "Português (Brasil)"),
        new(English, "English"),
    ];

    public static string Language { get; private set; } = Portuguese;

    public static void SetLanguage(string? code)
    {
        Language = string.Equals(code, English, StringComparison.OrdinalIgnoreCase) ? English : Portuguese;
        var culture = CultureInfo.GetCultureInfo(Language == English ? "en-US" : "pt-BR");
        CultureInfo.CurrentUICulture = culture;
        CultureInfo.DefaultThreadCurrentUICulture = culture;
    }

    /// <summary>Texto no idioma atual (a chave é o texto em pt-BR).</summary>
    public static string T(string text) =>
        Language == English && EnglishTexts.TryGetValue(text, out var translated) ? translated : text;

    public static bool HasEnglish(string text) => EnglishTexts.ContainsKey(text);

    private static readonly Dictionary<string, string> EnglishTexts = new(StringComparer.Ordinal)
    {
        // Menus
        ["_Contas"] = "_Accounts",
        ["_Adicionar conta…"] = "_Add account…",
        ["_Editar conta…"] = "_Edit account…",
        ["_Remover conta"] = "_Remove account",
        ["_Sair"] = "E_xit",
        ["_Buckets"] = "_Buckets",
        ["_Adicionar bucket existente…"] = "_Add existing bucket…",
        ["_Remover da lista"] = "_Remove from list",
        ["_Atualizar lista"] = "Re_fresh list",
        ["_Configuração do bucket (somente leitura)…"] = "Bucket _configuration (read-only)…",
        ["_Arquivos"] = "_Files",
        ["_Nova pasta…"] = "_New folder…",
        ["_Renomear…"] = "_Rename…",
        ["E_xcluir"] = "_Delete",
        ["Copiar _chave"] = "Copy _key",
        ["Copiar _URL"] = "Copy _URL",
        ["A_tualizar"] = "Re_fresh",
        ["_Enviar arquivos…"] = "_Upload files…",
        ["Enviar _pasta…"] = "Upload _folder…",
        ["_Baixar…"] = "Do_wnload…",
        ["C_opiar"] = "C_opy",
        ["Reco_rtar"] = "Cu_t",
        ["Co_lar aqui"] = "_Paste here",
        ["Gerar URLs de _compartilhamento…"] = "Generate _share URLs…",
        ["Alterar c_lasse de armazenamento…"] = "Change storage c_lass…",
        ["Alterar criptogra_fia…"] = "Change _encryption…",
        ["Restaurar do _Glacier…"] = "Restore from _Glacier…",
        ["_Buscar…"] = "_Search…",
        ["E_xportar lista para CSV…"] = "E_xport list to CSV…",
        ["Fe_rramentas"] = "_Tools",
        ["_Sincronizar pasta…"] = "_Sync folder…",
        ["_Uploads incompletos neste bucket…"] = "_Incomplete uploads in this bucket…",
        ["_Opções…"] = "_Options…",
        ["Aj_uda"] = "_Help",
        ["_Atalhos de teclado"] = "_Keyboard shortcuts",
        ["_Verificar atualizações…"] = "Check for _updates…",
        ["_Sobre o FileBrowser"] = "_About FileBrowser",
        ["_Tema"] = "_Theme",
        ["Igual ao _sistema"] = "Follow _system",
        ["_Claro"] = "_Light",
        ["_Escuro"] = "_Dark",
        ["_Idioma"] = "_Language",

        // Painel de contas
        ["CONTAS E BUCKETS"] = "ACCOUNTS AND BUCKETS",
        ["+ Conta"] = "+ Account",
        ["Adicionar conta (Ctrl+Alt+N)"] = "Add account (Ctrl+Alt+N)",
        ["Adicionar bucket"] = "Add bucket",
        ["Adiciona à conta um bucket que já existe. Nada é criado na nuvem."] = "Adds a bucket that already exists to the account. Nothing is created in the cloud.",
        ["Remover da lista"] = "Remove from list",
        ["Tira o bucket da lista desta conta. O bucket na nuvem não é alterado."] = "Removes the bucket from this account's list. The bucket in the cloud is not changed.",
        ["Atualizar lista de buckets"] = "Refresh bucket list",
        ["Filtrar buckets…"] = "Filter buckets…",
        ["Adicionar bucket existente…"] = "Add existing bucket…",
        ["Atualizar lista"] = "Refresh list",
        ["Adicionar conta…"] = "Add account…",
        ["Editar conta…"] = "Edit account…",
        ["Remover conta"] = "Remove account",

        // Barra do explorador
        ["⬆ Acima"] = "⬆ Up",
        ["Pasta acima (Backspace)"] = "Parent folder (Backspace)",
        ["Atualizar (F5)"] = "Refresh (F5)",
        ["Lista todas as chaves abaixo da pasta atual, sem hierarquia"] = "Lists every key below the current folder, without hierarchy",
        ["Nova pasta"] = "New folder",
        ["Renomear"] = "Rename",
        ["Excluir"] = "Delete",
        ["↑ Enviar"] = "↑ Upload",
        ["Enviar arquivos para a pasta atual (Ctrl+U). Também é possível arrastar arquivos e pastas para a lista."] = "Upload files to the current folder (Ctrl+U). You can also drag files and folders onto the list.",
        ["↑ Pasta"] = "↑ Folder",
        ["Enviar uma pasta inteira"] = "Upload a whole folder",
        ["↓ Baixar"] = "↓ Download",
        ["Baixar a seleção (Ctrl+D)"] = "Download the selection (Ctrl+D)",
        ["Gerar URL de compartilhamento (Ctrl+L)"] = "Generate share URL (Ctrl+L)",
        ["🔍 Buscar"] = "🔍 Search",
        ["Busca recursiva nesta pasta (Ctrl+F)"] = "Recursive search in this folder (Ctrl+F)",
        ["Colar"] = "Paste",
        ["Colar aqui os itens copiados/recortados (Ctrl+V) — pode ser outro bucket ou outra conta"] = "Paste copied/cut items here (Ctrl+V) — it can be another bucket or account",
        ["Filtrar nesta pasta…"] = "Filter this folder…",
        ["Nova pasta…"] = "New folder…",
        ["Renomear…"] = "Rename…",
        ["Baixar…"] = "Download…",
        ["Enviar arquivos…"] = "Upload files…",
        ["Copiar"] = "Copy",
        ["Recortar"] = "Cut",
        ["Colar aqui"] = "Paste here",
        ["Copiar chave"] = "Copy key",
        ["Copiar URL"] = "Copy URL",
        ["Gerar URL de compartilhamento…"] = "Generate share URL…",
        ["Alterar classe de armazenamento…"] = "Change storage class…",
        ["Alterar criptografia…"] = "Change encryption…",
        ["Restaurar do Glacier…"] = "Restore from Glacier…",
        ["Atualizar"] = "Refresh",
        ["Nome"] = "Name",
        ["Tamanho"] = "Size",
        ["Modificado"] = "Modified",
        ["Classe"] = "Class",

        // Aba Tarefas
        ["⏸ Pausar"] = "⏸ Pause",
        ["Pausar a seleção"] = "Pause the selection",
        ["▶ Retomar"] = "▶ Resume",
        ["Retomar a seleção"] = "Resume the selection",
        ["↻ Repetir"] = "↻ Retry",
        ["Tentar de novo a seleção"] = "Retry the selection",
        ["✕ Cancelar"] = "✕ Cancel",
        ["Cancelar a seleção (descarta o que foi enviado em partes)"] = "Cancel the selection (discards parts already uploaded)",
        ["Pausar todas"] = "Pause all",
        ["Retomar todas"] = "Resume all",
        ["Repetir falhas"] = "Retry failed",
        ["Limpar concluídas"] = "Clear finished",
        ["Pausar"] = "Pause",
        ["Retomar"] = "Resume",
        ["Tentar de novo"] = "Retry",
        ["Cancelar"] = "Cancel",
        ["Arquivo"] = "File",
        ["Tipo"] = "Type",
        ["Progresso"] = "Progress",
        ["Situação"] = "Status",
        ["Origem"] = "Source",
        ["Destino"] = "Target",

        // Abas de detalhe
        ["Propriedades"] = "Properties",
        ["Metadados"] = "Metadata",
        ["Salvar metadados"] = "Save metadata",
        ["Descartar alterações"] = "Discard changes",
        ["No S3, salvar copia o objeto sobre ele mesmo (classe e criptografia são mantidas)."] = "On S3, saving copies the object onto itself (class and encryption are kept).",
        ["ex.: max-age=3600"] = "e.g. max-age=3600",
        ["ex.: gzip"] = "e.g. gzip",
        ["Metadados de usuário (x-amz-meta-*)"] = "User metadata (x-amz-meta-*)",
        ["+ Adicionar"] = "+ Add",
        ["Remover"] = "Remove",
        ["Remover metadado"] = "Remove metadata entry",
        ["Salvar tags"] = "Save tags",
        ["Até 10 tags; chave até 128 e valor até 256 caracteres."] = "Up to 10 tags; key up to 128 and value up to 256 characters.",
        ["+ Adicionar tag"] = "+ Add tag",
        ["Remover tag"] = "Remove tag",
        ["Permissões"] = "Permissions",
        ["Proprietário: "] = "Owner: ",
        ["Somente leitura. Permissões são administradas no console do provedor (política do bucket / IAM)."] = "Read-only. Permissions are managed in the provider's console (bucket policy / IAM).",
        ["Quem"] = "Who",
        ["Permissão"] = "Permission",
        ["Mostrar como"] = "Show as",
        ["Automático"] = "Automatic",
        ["Texto"] = "Text",
        ["Hexadecimal"] = "Hexadecimal",
        ["Versões"] = "Versions",
        ["Restaurar esta versão"] = "Restore this version",
        ["Baixar versão…"] = "Download version…",
        ["Apagar versão…"] = "Delete version…",
        ["Atualizar versões"] = "Refresh versions",

        // Textos montados nos ViewModels
        ["Tarefas"] = "Tasks",
        ["itens exibidos"] = "items shown",
        ["itens exibidos — há mais itens nesta pasta"] = "items shown — there are more items in this folder",
        ["Atalhos de teclado"] = "Keyboard shortcuts",
        ["Sobre o FileBrowser"] = "About FileBrowser",

        // Ícones (nome acessível)
        ["Atualizar pasta"] = "Refresh folder",
    };
}
