using NodaTime;
using NodaTime.Text;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Volo.Abp;
using Volo.Abp.Application.Services;
using Volo.Abp.Domain.Repositories;

namespace SlotManagement.Slots
{
    public class SlotAppService : ApplicationService, ISlotAppService
    {
        private readonly IRepository<Slot, Guid> _slotRepository;

        public SlotAppService(IRepository<Slot, Guid> slotRepository)
            => _slotRepository = slotRepository;

        // ── POST /api/app/slots/generate ─────────────────────────────────────
        public async Task<GenerateSlotsResultDto> GenerateAsync(GenerateSlotsInput input)
        {
            try
            {
                // 1. Parse dates as NodaTime LocalDate
                var parseResult = LocalDatePattern.Iso.Parse(input.StartDate);
                if (!parseResult.Success)
                    throw new UserFriendlyException("Invalid StartDate format. Expected YYYY-MM-DD.");

                var startDate = parseResult.Value;

                var parseResult2 = LocalDatePattern.Iso.Parse(input.EndDate);
                if (!parseResult2.Success)
                    throw new UserFriendlyException("Invalid EndDate format. Expected YYYY-MM-DD.");

                var endDate = parseResult2.Value;

                // 2. Validate date range
                if (startDate > endDate)
                    throw new UserFriendlyException("StartDate must be less than or equal to EndDate.");

                if (input.SlotDuration <= 0)
                    throw new UserFriendlyException("SlotDuration must be greater than 0.");

                // 3. Resolve time zone from TZDB (e.g., "Africa/Cairo", "America/New_York")
                var tz = DateTimeZoneProviders.Tzdb.GetZoneOrNull(input.TimeZone)
                    ?? throw new UserFriendlyException($"Unknown time zone identifier: '{input.TimeZone}'. Use TZDB format e.g. 'America/New_York'.");

                var slotDuration = Duration.FromMinutes(input.SlotDuration);
                var slots = new List<Slot>(1000);

                // 4. Iterate each date in the range
                for (var date = startDate; date <= endDate; date = date.PlusDays(1))
                {
                    var startOfDay = date.AtStartOfDayInZone(tz);
                    var endOfDay = date.PlusDays(1).AtStartOfDayInZone(tz).ToInstant();
                    var currentInstant = startOfDay.ToInstant();

                    // 5. Loop through the day, creating one slot per duration interval
                    while (true)
                    {
                        var slotEndInstant = currentInstant + slotDuration;

                        if (slotEndInstant > endOfDay) break;

                        slots.Add(new Slot(
                            startInstant: currentInstant,
                            endInstant: slotEndInstant,
                            creationTimeZone: input.TimeZone,
                            status: SlotStatus.Available
                        ));

                        currentInstant = slotEndInstant;
                    }
                }

                await _slotRepository.InsertManyAsync(slots);
                await CurrentUnitOfWork.SaveChangesAsync();
                return new GenerateSlotsResultDto { TotalSlotsCreated = slots.Count };
            }
            catch (UserFriendlyException)
            {
                throw;
            }
            catch (Exception ex)
            {
                Logger.LogError(ex, "Error in GenerateAsync");
                throw;
            }
        }

        // ── GET /api/app/slots/next ──────────────────────────────────────────
        public async Task<List<SlotDto>> GetNextAvailableAsync(string timeZone, int count = 20)
        {
            try
            {
                var tz = DateTimeZoneProviders.Tzdb.GetZoneOrNull(timeZone)
                    ?? throw new UserFriendlyException($"Unknown time zone identifier: '{timeZone}'.");

                var now = SystemClock.Instance.GetCurrentInstant();

                var allSlots = await _slotRepository.GetListAsync();

                var nextSlots = allSlots
                    .Where(s => s.Status == SlotStatus.Available && s.StartInstant > now)
                    .OrderBy(s => s.StartInstant)
                    .Take(count)
                    .ToList();

                return nextSlots.Select(s =>
                {
                    var localStart = s.StartInstant.InZone(tz);
                    var localEnd = s.EndInstant.InZone(tz);
                    var durationMinutes = (int)(s.EndInstant - s.StartInstant).TotalMinutes;

                    return new SlotDto
                    {
                        LocalStartTime = localStart.ToString("yyyy-MM-dd HH:mm (z)", null),
                        LocalEndTime = localEnd.ToString("yyyy-MM-dd HH:mm (z)", null),
                        DurationMinutes = durationMinutes,
                        TimeZone = timeZone,
                        IsBookable = true
                    };
                }).ToList();
            }
            catch (UserFriendlyException)
            {
                throw;
            }
            catch (Exception ex)
            {
                Logger.LogError(ex, "Error in GetNextAvailableAsync");
                throw;
            }
        }

        // ── PUT /api/app/slots/{id}/book ─────────────────────────────────────
        public async Task BookAsync(Guid slotId)
        {
            try
            {
                var slot = await _slotRepository.GetAsync(slotId);

                if (slot.Status == SlotStatus.Booked)
                    throw new UserFriendlyException("This slot is already booked.");

                var now = SystemClock.Instance.GetCurrentInstant();
                if (slot.StartInstant <= now)
                    throw new UserFriendlyException("Cannot book a slot that has already started or passed.");

                slot.Status = SlotStatus.Booked;

                await _slotRepository.UpdateAsync(slot, autoSave: true);
            }
            catch (UserFriendlyException)
            {
                throw;
            }
            catch (Exception ex)
            {
                Logger.LogError(ex, "Error in BookAsync");
                throw;
            }
        }
    }
}