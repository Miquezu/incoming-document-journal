using CommunityToolkit.Mvvm.ComponentModel;
using Journal.Contracts;

namespace Journal.Client;

public partial class TripChoice : ObservableObject
{
    public IReadOnlyList<EmployeeInfo> EmployeeOptions { get; }
    [ObservableProperty] private EmployeeInfo? employee;
    [ObservableProperty] private string employeeText = "";
    [ObservableProperty] private DateTime? from;
    [ObservableProperty] private DateTime? to;
    [ObservableProperty] private string city = "";
    [ObservableProperty] private string organization = "";

    public TripChoice(IEnumerable<EmployeeInfo> staff, BusinessTrip trip)
    {
        EmployeeOptions = staff.Where(e => e.IsActive || e.Id == trip.EmployeeId).ToArray();
        Employee = EmployeeOptions.FirstOrDefault(e => e.Id == trip.EmployeeId);
        EmployeeText = Employee?.FullName ?? trip.FullName;
        From = trip.From?.ToDateTime(TimeOnly.MinValue); To = trip.To?.ToDateTime(TimeOnly.MinValue);
        City = trip.City; Organization = trip.Organization;
    }

    internal BusinessTrip Read() => new(Employee?.FullName == EmployeeText ? Employee?.Id : null,
        Employee?.FullName == EmployeeText ? "" : EmployeeText,
        From.HasValue ? DateOnly.FromDateTime(From.Value) : null, To.HasValue ? DateOnly.FromDateTime(To.Value) : null, City, Organization);
}
