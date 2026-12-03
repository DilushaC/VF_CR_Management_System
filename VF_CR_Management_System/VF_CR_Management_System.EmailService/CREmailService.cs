using Dapper;
using NETCore.MailKit.Core;
using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using VF_CR_Management_System.Business.Authentication;
using VF_CR_Management_System.Business.ChangeRequestHandler;
using VF_CR_Management_System.Business.ConnectionHandler;
using VF_CR_Management_System.Business.EmailHandler;
using VF_CR_Management_System.Data.Models;

namespace VF_CR_Management_System.EmailService
{
    public class CREmailService
    {
        private readonly VF_CR_Management_System.Business.EmailHandler.IEmailService _emailService;
        private readonly IChangeRequestService _changeRequestService;
        private readonly ADAuthentication _aDAuthentication;
        private readonly _ConnectionService _connectionService;

        public CREmailService(
            VF_CR_Management_System.Business.EmailHandler.IEmailService emailService,
            IChangeRequestService changeRequestService,
            ADAuthentication aDAuthentication,
            _ConnectionService connectionService)
        {
            _emailService = emailService;
            _changeRequestService = changeRequestService;
            _aDAuthentication = aDAuthentication;
            _connectionService = connectionService;
        }

        /// <summary>
        /// Represents one pending approval row, with the resolved recipient email
        /// filled in after looking it up in UserManagementRevamp.
        /// </summary>
        private class PendingApprovalRow
        {
            public int ApprovalID { get; set; }
            public int CRID { get; set; }
            public int StepID { get; set; }
            public int AssignedBy { get; set; }
            public int AssignedTo { get; set; }
            public DateTime? AssignedDate { get; set; }
            public DateTime? TargetDate { get; set; }
            public string Email { get; set; } // resolved from Users table
        }

        /// <summary>
        /// Maps Approval.StepID to the Razor template that should be used for that step's
        /// reminder email. Fill in / adjust the remaining steps as needed.
        /// </summary>
        private static readonly Dictionary<int, string> StepTemplateMap = new Dictionary<int, string>
        {
            { 1, "DivisionHeadApproval" },
            // { 2, "TechnicalAssessmentAssigned" },
            // { 3, "ISSecurityApproval" },
            // { 4, "..." },
            // TODO: add the rest of the StepID -> TemplateName mappings here
        };

        public async Task SendReminder1()
        {
            // 1. Get all pending approvals (IsApproved IS NULL, Active = 1)
            var approvalQuery = @"
                SELECT [ApprovalID]
                      ,[CRID]
                      ,[StepID]
                      ,[AssignedBy]
                      ,[AssignedTo]
                      ,[AssignedDate]
                      ,[TargetDate]
                FROM [CRManagementDB].[dbo].[Approval]
                WHERE [IsApproved] IS NULL
                  AND [Active] = 1";

            var approvalParams = new DynamicParameters();
            var approvalTable = _connectionService.ReturnWithPara(approvalQuery, approvalParams);

            var pendingApprovals = approvalTable.AsEnumerable().Select(row => new PendingApprovalRow
            {
                ApprovalID = Convert.ToInt32(row["ApprovalID"]),
                CRID = Convert.ToInt32(row["CRID"]),
                StepID = Convert.ToInt32(row["StepID"]),
                AssignedBy = row["AssignedBy"] == DBNull.Value ? 0 : Convert.ToInt32(row["AssignedBy"]),
                AssignedTo = Convert.ToInt32(row["AssignedTo"]),
                AssignedDate = row["AssignedDate"] == DBNull.Value ? (DateTime?)null : Convert.ToDateTime(row["AssignedDate"]),
                TargetDate = row["TargetDate"] == DBNull.Value ? (DateTime?)null : Convert.ToDateTime(row["TargetDate"])
            }).ToList();

            if (!pendingApprovals.Any())
            {
                Console.WriteLine("No pending approvals found.");
                return;
            }

            // 2. Skip ones already notified (dedup against EmailNotification)
            var alreadyNotified = GetAlreadyNotified(pendingApprovals.Select(p => p.CRID).Distinct().ToList());

            pendingApprovals = pendingApprovals
                .Where(p => !alreadyNotified.Contains((p.CRID, p.StepID, p.AssignedTo)))
                .ToList();

            if (!pendingApprovals.Any())
            {
                Console.WriteLine("All pending approvals already notified.");
                return;
            }

            // 3. Resolve AssignedTo (Users.Id) -> Email from UserManagementRevamp
            var userIds = pendingApprovals.Select(p => p.AssignedTo).Distinct().ToList();
            var emailLookup = GetUserEmails(userIds);

            foreach (var approval in pendingApprovals)
            {
                if (!emailLookup.TryGetValue(approval.AssignedTo, out var toEmail) || string.IsNullOrWhiteSpace(toEmail))
                {
                    Console.WriteLine($"No email found for AssignedTo UserId={approval.AssignedTo} (ApprovalID={approval.ApprovalID}). Skipping.");
                    continue;
                }

                if (!StepTemplateMap.TryGetValue(approval.StepID, out var templateName))
                {
                    Console.WriteLine($"No template mapped for StepID={approval.StepID} (ApprovalID={approval.ApprovalID}). Skipping.");
                    continue;
                }

                // EmailRequest.Model is a plain int, not an arbitrary object, so we pass
                // CRID through. If the Razor template needs more (CR title, division, etc.)
                // it must look those up itself (e.g. via IChangeRequestService) using this CRID.
                var request = new EmailRequest
                {
                    To = toEmail,
                    Subject = "CR Management System | Pending Action Reminder",
                    TemplateName = templateName,
                    Model = approval.CRID
                };

                try
                {
                    await _emailService.SendAsync(request);

                    // 4. Record it so this approval isn't re-emailed next run
                    InsertEmailNotification(approval.CRID, approval.AssignedTo, approval.StepID, toEmail);
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"Failed to send reminder for ApprovalID={approval.ApprovalID}: {ex}");
                }
            }
        }

        /// <summary>
        /// Looks up emails for a set of UserManagementRevamp.Users.Id values.
        /// </summary>
        private Dictionary<int, string> GetUserEmails(List<int> userIds)
        {
            var result = new Dictionary<int, string>();
            if (!userIds.Any()) return result;

            // AssignedTo matches Users.UserName (not Users.Id) — UserName just happens
            // to be stored as a numeric string (e.g. "4537"), which is why they look
            // like IDs at a glance.
            var userNames = userIds.Select(id => id.ToString()).ToList();

            var userQuery = @"
                SELECT [UserName], [Email]
                FROM [UserManagementRevamp].[dbo].[Users]
                WHERE [UserName] IN @UserNames
                  AND [IsActive] = 1";

            var userParams = new DynamicParameters();
            userParams.Add("@UserNames", userNames);

            var usersTable = _connectionService.ReturnWithPara2(userQuery, userParams);

            foreach (DataRow row in usersTable.Rows)
            {
                var userName = row["UserName"]?.ToString();
                var email = row["Email"]?.ToString();
                if (!string.IsNullOrEmpty(userName) && int.TryParse(userName, out var id) && !result.ContainsKey(id))
                {
                    result.Add(id, email);
                }
            }

            return result;
        }

        /// <summary>
        /// Returns the set of (CRID, StepID, AssignedTo-as-EmpNo) combinations already
        /// present in EmailNotification, so SendReminder1 doesn't re-send duplicates.
        /// NOTE: EmailNotification.EmpNo is assumed to store the same Users.Id value as
        /// Approval.AssignedTo. Adjust the column mapping if EmpNo actually means
        /// something else in your schema.
        /// </summary>
        private HashSet<(int CRID, int StepID, int AssignedTo)> GetAlreadyNotified(List<int> crIds)
        {
            var result = new HashSet<(int, int, int)>();
            if (!crIds.Any()) return result;

            var query = @"
                SELECT [CRID], [StepID], [EmpNo]
                FROM [CRManagementDB].[dbo].[EmailNotification]
                WHERE [CRID] IN @CRIds
                  AND [Active] = 1";

            var queryParams = new DynamicParameters();
            queryParams.Add("@CRIds", crIds);

            var table = _connectionService.ReturnWithPara(query, queryParams);

            foreach (DataRow row in table.Rows)
            {
                result.Add((
                    Convert.ToInt32(row["CRID"]),
                    Convert.ToInt32(row["StepID"]),
                    Convert.ToInt32(row["EmpNo"])
                ));
            }

            return result;
        }

        /// <summary>
        /// Logs the sent reminder into EmailNotification so a later run of this
        /// scheduled task doesn't email the same person for the same CR/step again.
        /// </summary>
        private void InsertEmailNotification(int crId, int empNo, int stepId, string emailTo)
        {
            var insertQuery = @"
                INSERT INTO [CRManagementDB].[dbo].[EmailNotification]
                    ([CRID], [EmpNo], [EmailTo], [SentDate], [StepID], [Active])
                VALUES
                    (@CRID, @EmpNo, @EmailTo, @SentDate, @StepID, 1)";

            var insertParams = new DynamicParameters();
            insertParams.Add("@CRID", crId);
            insertParams.Add("@EmpNo", empNo);
            insertParams.Add("@EmailTo", emailTo);
            insertParams.Add("@SentDate", DateTime.Now);
            insertParams.Add("@StepID", stepId);

            _connectionService.ExecuteWithPara(insertQuery, insertParams);
        }
    }
}
