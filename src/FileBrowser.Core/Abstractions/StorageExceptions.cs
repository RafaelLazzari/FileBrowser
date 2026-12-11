namespace FileBrowser.Core.Abstractions;

/// <summary>Erro de armazenamento independente de provedor. Provedores traduzem exceções do SDK para estes tipos.</summary>
public class StorageException : Exception
{
    public StorageException()
    {
    }

    public StorageException(string message)
        : base(message)
    {
    }

    public StorageException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

public class StorageNotFoundException : StorageException
{
    public StorageNotFoundException()
    {
    }

    public StorageNotFoundException(string message)
        : base(message)
    {
    }

    public StorageNotFoundException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>A credencial foi aceita, mas não tem permissão para a operação (HTTP 403).</summary>
public class StorageAccessDeniedException : StorageException
{
    public StorageAccessDeniedException()
    {
    }

    public StorageAccessDeniedException(string message)
        : base(message)
    {
    }

    public StorageAccessDeniedException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

public class StorageConflictException : StorageException
{
    public StorageConflictException()
    {
    }

    public StorageConflictException(string message)
        : base(message)
    {
    }

    public StorageConflictException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
