using Expertise.Domain.Organizations;
using Expertise.Infrastructure.Admin;

namespace Expertise.Web.Models;

public record AdminStaffViewModel(Organization Organization, List<StaffMember> Staff, IReadOnlyList<string> AssignableRoles,
    List<RegistrationRequest> Requests);

public record AdminConflictsViewModel(List<ConflictRuleRow> Rules, List<Option> Experts, List<Option> Customers);
