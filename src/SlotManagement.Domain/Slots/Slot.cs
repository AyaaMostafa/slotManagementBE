using NodaTime;
using System;
using System.Reflection.Metadata;
using Volo.Abp.Domain.Entities.Auditing;

namespace SlotManagement.Slots;

public class Slot : AuditedAggregateRoot<Guid>
{
    public Instant StartInstant { get; set; }
    public Instant EndInstant { get; set; }

    public string CreationTimeZone { get; set; } = default!;

    public SlotStatus Status { get; set; }

    private Slot() { }

    public Slot(
        Instant startInstant,
        Instant endInstant,
        string creationTimeZone,
        SlotStatus status = SlotStatus.Available)
    {
        StartInstant = startInstant;
        EndInstant = endInstant;
        CreationTimeZone = creationTimeZone;
        Status = status;
    }
}