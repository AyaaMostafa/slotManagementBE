using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Text;

namespace SlotManagement.Slots
{
    public class GenerateSlotsInput
    {
        [Required]
        public string StartDate { get; set; } = default!;   

        [Required]
        public string EndDate { get; set; } = default!;      

        [Required]
        public string TimeZone { get; set; } = default!;    

        [Range(1, int.MaxValue, ErrorMessage = "SlotDuration must be greater than 0.")]
        public int SlotDuration { get; set; }                
    }
}
