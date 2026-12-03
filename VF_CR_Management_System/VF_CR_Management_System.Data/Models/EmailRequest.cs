using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace VF_CR_Management_System.Data.Models
{
    public class EmailRequest
    {
        public string To { get; set; }
        public string Subject { get; set; }
        public string TemplateName { get; set; }
        //public PolicyManagementProcess Model { get; set; }
        public ADUserModel AdModel { get; set; }
        public int Model { get; set; }
        public List<string> ccEmailsModel { get; set; } = new();
        //public T ModelList { get; set; }

    }
}
