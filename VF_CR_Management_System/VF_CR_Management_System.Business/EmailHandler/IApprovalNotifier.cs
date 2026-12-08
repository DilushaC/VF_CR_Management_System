using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace VF_CR_Management_System.Business.EmailHandler
{
    public interface IApprovalNotifier
    {
        Task NotifyDivisionHeadApprovalAssignedAsync(int crId, int approvalId, int assignedToUserId);
        Task NotifyAssessmentAssignedAsync(int crId, int approvalId, int assignedToUserId);
        Task NotifyTesterAssignedAsync(int crId, int approvalId, int assignedToUserId);
        Task NotifySecurityAssignedAsync(int crId, int approvalId, int assignedToUserId);
    }
}
