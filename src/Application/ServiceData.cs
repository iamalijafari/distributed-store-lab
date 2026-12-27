namespace StoreLab.Application;

public record Product(string Id, string Name, int Cents, int Stock);
public record ProductEdit(string Name, int Cents, int AddStock);
public record Account(Guid Id, string Name, string Role, string Hash);
public record WalletSummary(int Approved, int Declined);

public interface IServiceData
{
    IReadOnlyList<Product> Catalog();
    void SaveProduct(string id, ProductEdit edit);
    WalletSummary WalletSummary(Guid owner);
    string? Notice(Guid owner, Guid id);
    Account? FindAccount(string name);
    void SeedAccount(Account account);
}

public sealed class CatalogHandler(IServiceData data)
{
    public IReadOnlyList<Product> List() => data.Catalog();

    public bool Save(string id, ProductEdit edit)
    {
        if (id.Length is < 1 or > 40 || !id.All(c => char.IsAsciiLetterOrDigit(c) || c == '-') ||
            string.IsNullOrWhiteSpace(edit.Name) || edit.Name.Length > 80 || edit.Cents is < 1 or > 100000 ||
            edit.AddStock is < 0 or > 1000) return false;
        data.SaveProduct(id, edit);
        return true;
    }
}
