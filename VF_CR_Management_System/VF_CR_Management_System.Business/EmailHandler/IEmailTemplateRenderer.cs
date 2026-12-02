using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace VF_CR_Management_System.Business.EmailHandler
{
    public interface IEmailTemplateRenderer
    {
        Task<string> RenderAsync(string templateName, object model);
    }
}
