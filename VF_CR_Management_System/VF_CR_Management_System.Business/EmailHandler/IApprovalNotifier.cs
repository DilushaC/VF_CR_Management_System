using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace VF_CR_Management_System.Business.EmailHandler
{
    public interface IApprovalNotifier
    {
        /// <summary>
        /// Sends an immediate "Division Head Approval" notification to the user
        /// who was just assigned the approval, for one specific ApprovalID.
        /// Must never throw — callers treat email as best-effort and do not
        /// want a notification failure to roll back a Change Request action.
        /// </summary>
        Task NotifyDivisionHeadApprovalAssignedAsync(int crId, int approvalId, int assignedToUserId);
    }
}
