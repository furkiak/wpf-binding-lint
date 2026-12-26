using System.Collections.ObjectModel;

namespace BrokenApp;

public class MainViewModel
{
    public string Title => "Orders";
    public string status = "Ready";
    public Customer Customer { get; } = new();
    public ObservableCollection<Order> Orders { get; } = [new(1001, 20), new(1002, 35)];
    public decimal Total => Orders.Sum(o => o.Amount);
}

public class Customer
{
    public string FullName { get; set; } = "Ada Lovelace";
    internal string Email { get; set; } = "ada@example.com";
}

public record Order(int Number, decimal Amount);
