using System.ComponentModel.DataAnnotations;

namespace Expertise.Domain.Organizations;

public enum OrganizationType
{
    [Display(Name = "Палата / оператор")] Chamber,
    [Display(Name = "Экспертная организация")] ExpertOrganization,
    [Display(Name = "Заказчик")] Customer
}

public class Organization
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public required string Name { get; set; }

    /// <summary>БИН — бизнес-идентификационный номер (12 цифр).</summary>
    public required string Bin { get; set; }

    public OrganizationType Type { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}
