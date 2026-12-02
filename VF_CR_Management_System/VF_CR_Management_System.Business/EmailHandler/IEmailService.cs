using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using VF_CR_Management_System.Data.Models;

namespace VF_CR_Management_System.Business.EmailHandler
{
    public interface IEmailService
    {
        Task SendAsync(EmailRequest request);
        //Task SendAsync2(EmailRequest<List<Complaint_ManageProcessModel>> request);
    }
}
