using System;
using System.Collections.Generic;
using System.Text;

namespace SlotManagement.Slots
{
    public class SlotDto
    {

        public string LocalStartTime { get; set; } = default!; 
        public string LocalEndTime { get; set; } = default!;
        public int DurationMinutes { get; set; }
        public string TimeZone { get; set; } = default!;
        public bool IsBookable { get; set; }
    }
}
