using Dapper;
using NETCore.MailKit.Core;
using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using VF_CR_Management_System.Business.Authentication;
using VF_CR_Management_System.Business.ConnectionHandler;
using VF_CR_Management_System.Business.EmailHandler;
using VF_CR_Management_System.Data.Models;

namespace VF_CR_Management_System.EmailService
{
    public class CREmailService : IApprovalNotifier
    {
        private readonly VF_CR_Management_System.Business.EmailHandler.IEmailService _emailService;
        private readonly ADAuthentication _aDAuthentication;
        private readonly _ConnectionService _connectionService;

        public CREmailService(
            VF_CR_Management_System.Business.EmailHandler.IEmailService emailService,
            ADAuthentication aDAuthentication,
            _ConnectionService connectionService)
        {
            _emailService = emailService;
            _aDAuthentication = aDAuthentication;
            _connectionService = connectionService;
        }

        private class PendingApprovalRow
        {
            public int ApprovalID { get; set; }
            public int CRID { get; set; }
            public int StepID { get; set; }
            public int AssignedBy { get; set; }
            public int AssignedTo { get; set; }
            public DateTime? AssignedDate { get; set; }
            public DateTime? TargetDate { get; set; }
        }

        private class UserInfo
        {
            public string UserName { get; set; }
            public string FullName { get; set; }
            public string Email { get; set; }
        }

        private static readonly Dictionary<int, string> StepTemplateMap = new Dictionary<int, string>
        {
            { 1,  "DivisionHeadApproval" },
            { 4,  "DeveloperDocumentation" },
            { 10, "TesterAssignment" },
            { 3, "ISOfficerApprovalRequest" },
            { 17, "DivisionHeadDevDocsApproval" },
            { 20, "DivisionHeadSecurityApproval" } // Division Head Security Approval
            // { 5, "ISSecurityApproval" }, // uncomment once you've confirmed this is the real StepID for Security in your workflow
            // TODO: add the rest of the StepID -> TemplateName mappings here
        };

        private const int DivisionHeadStepID = 1;
        private const string DivisionHeadApprovalTemplate = "DivisionHeadApproval";
        private const string DivisionHeadRejectionTemplate = "DivisionHeadRejection";

        private const int AssessmentNotifyStepKey = 1002;
        private const int TesterNotifyStepKey = 1003;
        private const int SecurityNotifyStepKey = 1005; // StepOrder 5 = Security

        private const string AssessmentTemplate = "DeveloperDocumentation";
        private const string TesterTemplate = "TesterAssignment"; // rename to match your actual .cshtml file name
        private const string SecurityTemplate = "ISOfficerApprovalRequest"; // rename to match your actual .cshtml file name

        // Division Head Security Approval
        private const int DivisionHeadSecurityApprovalStepID = 20;
        private const string DivisionHeadSecurityApprovalTemplate = "DivisionHeadSecuirtyApproval"; // rename to match your actual .cshtml file name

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

            var alreadyNotified = GetAlreadyNotified(pendingApprovals.Select(p => p.CRID).Distinct().ToList());

            pendingApprovals = pendingApprovals
                .Where(p => !alreadyNotified.Contains((p.CRID, p.StepID, p.AssignedTo)))
                .ToList();

            if (!pendingApprovals.Any())
            {
                Console.WriteLine("All pending approvals already notified.");
                return;
            }

            // 3. Pull the ChangeRequest rows these approvals belong to, in one batch
            var crIds = pendingApprovals.Select(p => p.CRID).Distinct().ToList();
            var crLookup = GetChangeRequests(crIds);

            // 4. Pull reference data in one batch each (Priority / Module / Division)
            var priorityLookup = GetPriorities();
            var moduleLookup = GetModules();
            var divisionLookup = GetDivisions();

            // 5. Resolve every UserName we'll need in one batch: approval assignees
            // (Division Head etc.) AND each CR's requester (ChangeRequest.UserName).
            var assigneeUserNames = pendingApprovals.Select(p => p.AssignedTo.ToString());
            var requesterUserNames = crLookup.Values
                .Select(cr => cr.UserName)
                .Where(u => !string.IsNullOrWhiteSpace(u));

            var allUserNames = assigneeUserNames.Union(requesterUserNames, StringComparer.OrdinalIgnoreCase).ToList();
            var userLookup = GetUsers(allUserNames); // key: UserName (string)

            foreach (var approval in pendingApprovals)
            {
                var assignedToUserName = approval.AssignedTo.ToString();

                if (!userLookup.TryGetValue(assignedToUserName, out var assigneeUser) || string.IsNullOrWhiteSpace(assigneeUser.Email))
                {
                    Console.WriteLine($"No email found for AssignedTo UserName={assignedToUserName} (ApprovalID={approval.ApprovalID}). Skipping.");
                    continue;
                }

                if (!StepTemplateMap.TryGetValue(approval.StepID, out var templateName))
                {
                    Console.WriteLine($"No template mapped for StepID={approval.StepID} (ApprovalID={approval.ApprovalID}). Skipping.");
                    continue;
                }

                if (!crLookup.TryGetValue(approval.CRID, out var cr))
                {
                    Console.WriteLine($"No ChangeRequest row found for CRID={approval.CRID} (ApprovalID={approval.ApprovalID}). Skipping.");
                    continue;
                }

                // Populate the ChangeRequest's own display-only properties directly,
                // so the template can read Division/Module/Priority/RequestedBy
                // straight off the model with no separate view-model class.
                cr.Division = divisionLookup.TryGetValue(cr.DivisionID, out var divName) ? divName : "-";
                cr.Module = moduleLookup.TryGetValue(cr.ModuleID, out var modName) ? modName : "-";
                cr.Priority = priorityLookup.TryGetValue(cr.PriorityID, out var prioName) ? prioName : "-";

                if (!string.IsNullOrWhiteSpace(cr.UserName) && userLookup.TryGetValue(cr.UserName, out var requesterUser))
                {
                    // "4537 - Dilusha Fernando"
                    cr.RequestedBy = $"{cr.UserName} - {requesterUser.FullName}";
                }
                else
                {
                    cr.RequestedBy = cr.UserName ?? "-";
                }

                var request = new EmailRequest
                {
                    To = assigneeUser.Email,
                    Subject = "CR Management System | Pending Action Reminder",
                    TemplateName = templateName,
                    Model = approval.CRID,
                    CrModel = cr // the ChangeRequest itself is the Razor model
                };

                try
                {
                    await _emailService.SendAsync(request);

                    // Record it so this approval isn't re-emailed next run
                    InsertEmailNotification(approval.CRID, approval.AssignedTo, approval.StepID, assigneeUser.Email);
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"Failed to send reminder for ApprovalID={approval.ApprovalID}: {ex}");
                }
            }
        }


        public async Task SendRejectionNotification1()
        {
            try
            {
                Console.WriteLine("[Rejection] Starting rejection notification process.");

                // 1. Get rejected Division Head approvals
                var approvalQuery = @"
            SELECT
                ApprovalID,
                CRID,
                StepID,
                AssignedBy,
                AssignedTo,
                AssignedDate,
                TargetDate
            FROM CRManagementDB.dbo.Approval
            WHERE StepID = @StepID
              AND IsApproved = 0
              AND Active = 1";

                var parameters = new DynamicParameters();
                parameters.Add("@StepID", DivisionHeadStepID);

                var approvalTable = _connectionService.ReturnWithPara(
                    approvalQuery, parameters);

                Console.WriteLine(
                    $"[Rejection] Found {approvalTable.Rows.Count} rejected approvals.");

                if (approvalTable.Rows.Count == 0)
                {
                    Console.WriteLine("[Rejection] No rejected approvals found.");
                    return;
                }

                var rejectedApprovals = approvalTable.AsEnumerable()
                    .Select(row => new PendingApprovalRow
                    {
                        ApprovalID = Convert.ToInt32(row["ApprovalID"]),
                        CRID = Convert.ToInt32(row["CRID"]),
                        StepID = Convert.ToInt32(row["StepID"]),
                        AssignedBy = row["AssignedBy"] == DBNull.Value
                            ? 0 : Convert.ToInt32(row["AssignedBy"]),
                        AssignedTo = row["AssignedTo"] == DBNull.Value
                            ? 0 : Convert.ToInt32(row["AssignedTo"]),
                        AssignedDate = row["AssignedDate"] == DBNull.Value
                            ? (DateTime?)null
                            : Convert.ToDateTime(row["AssignedDate"]),
                        TargetDate = row["TargetDate"] == DBNull.Value
                            ? (DateTime?)null
                            : Convert.ToDateTime(row["TargetDate"])
                    })
                    .ToList();

                // 2. Retrieve all related Change Requests
                var crIds = rejectedApprovals
                    .Select(x => x.CRID)
                    .Distinct()
                    .ToList();

                var crLookup = GetChangeRequests(crIds);

                // 3. Retrieve reference data
                var priorityLookup = GetPriorities();
                var moduleLookup = GetModules();
                var divisionLookup = GetDivisions();

                // 4. Collect requester usernames and rejecter employee numbers
                var requesterUserNames = crLookup.Values
                    .Select(x => x.UserName)
                    .Where(x => !string.IsNullOrWhiteSpace(x));

                var rejecterUserNames = rejectedApprovals
                    .Where(x => x.AssignedTo > 0)
                    .Select(x => x.AssignedTo.ToString());

                var allUserNames = requesterUserNames
                    .Union(rejecterUserNames, StringComparer.OrdinalIgnoreCase)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                var userLookup = GetUsers(allUserNames);

                Console.WriteLine(
                    $"[Rejection] Retrieved {userLookup.Count} user records.");

                // 5. Process rejected approvals
                foreach (var approval in rejectedApprovals)
                {
                    try
                    {
                        Console.WriteLine(
                            $"[Rejection] Processing ApprovalID={approval.ApprovalID}, CRID={approval.CRID}");

                        // Get Change Request
                        if (!crLookup.TryGetValue(approval.CRID, out var cr))
                        {
                            Console.WriteLine(
                                $"[Rejection] Change Request not found: CRID={approval.CRID}");
                            continue;
                        }

                        // Original requester
                        var requesterUserName = cr.UserName;

                        if (string.IsNullOrWhiteSpace(requesterUserName))
                        {
                            Console.WriteLine(
                                $"[Rejection] Requester username is missing for CRID={approval.CRID}");
                            continue;
                        }

                        if (!int.TryParse(requesterUserName, out var requesterEmpNo))
                        {
                            Console.WriteLine(
                                $"[Rejection] Requester username is not a valid employee number: {requesterUserName}");
                            continue;
                        }

                        if (!userLookup.TryGetValue(
                            requesterUserName, out var requesterUser) ||
                            string.IsNullOrWhiteSpace(requesterUser.Email))
                        {
                            Console.WriteLine(
                                $"[Rejection] Requester email not found: {requesterUserName}");
                            continue;
                        }

                        // 6. Check whether rejection notification was already sent
                        if (IsNotificationAlreadySent(
                            approval.CRID,
                            requesterEmpNo,
                            approval.StepID,
                            "ApprovalRejected"))
                        {
                            Console.WriteLine(
                                $"[Rejection] Already notified. CRID={approval.CRID}, Requester={requesterUserName}");
                            continue;
                        }

                        // 7. Populate Change Request display properties
                        cr.Division = divisionLookup.TryGetValue(
                            cr.DivisionID, out var divisionName)
                            ? divisionName : "-";

                        cr.Module = moduleLookup.TryGetValue(
                            cr.ModuleID, out var moduleName)
                            ? moduleName : "-";

                        cr.Priority = priorityLookup.TryGetValue(
                            cr.PriorityID, out var priorityName)
                            ? priorityName : "-";

                        cr.RequestedBy =
                            $"{requesterUserName} - {requesterUser.FullName}";

                        // Identify the person who rejected the CR
                        var rejecterUserName = approval.AssignedTo.ToString();

                        cr.ApproverUserName =
                            userLookup.TryGetValue(
                                rejecterUserName, out var rejecterUser)
                            ? $"{rejecterUserName} - {rejecterUser.FullName}"
                            : rejecterUserName;

                        // 8. Prepare rejection email
                        var emailRequest = new EmailRequest
                        {
                            To = requesterUser.Email,
                            Subject = "CR Management System | Division Head Rejection",
                            TemplateName = DivisionHeadRejectionTemplate,
                            Model = approval.CRID,
                            CrModel = cr
                        };

                        Console.WriteLine(
                            $"[Rejection] Sending email to {requesterUser.Email}");

                        // 9. Send email
                        await _emailService.SendAsync(emailRequest);

                        // 10. Record successful notification
                        InsertEmailNotification(
                            approval.CRID,
                            requesterEmpNo,
                            approval.StepID,
                            requesterUser.Email,
                            "ApprovalRejected");

                        Console.WriteLine(
                            $"[Rejection] Successfully sent email. CRID={approval.CRID}, ApprovalID={approval.ApprovalID}");
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine(
                            $"[Rejection] Error processing ApprovalID={approval.ApprovalID}: {ex}");
                    }
                }

                Console.WriteLine("[Rejection] Notification process completed.");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[Rejection] General error: {ex}");
            }
        }


        private bool IsNotificationAlreadySent(
            int crId,
            int empNo,
            int stepId,
            string notificationType)
        {
            var query = @"
                SELECT COUNT(1)
                FROM CRManagementDB.dbo.EmailNotification
                WHERE CRID = @CRID
                  AND EmpNo = @EmpNo
                  AND StepID = @StepID
                  AND NotificationType = @NotificationType
                  AND Active = 1";

            var parameters = new DynamicParameters();

            parameters.Add("@CRID", crId);
            parameters.Add("@EmpNo", empNo);
            parameters.Add("@StepID", stepId);
            parameters.Add("@NotificationType", notificationType);

            var result = _connectionService.ReturnWithPara(
                query, parameters);

            return result.Rows.Count > 0 &&
                   Convert.ToInt32(result.Rows[0][0]) > 0;
        }



        public async Task NotifyDivisionHeadApprovalAssignedAsync(int crId, int approvalId, int assignedToUserId)
        {
            await NotifyStepAssignedAsync(
                crId, approvalId, assignedToUserId,
                stepKey: DivisionHeadStepID,
                templateName: DivisionHeadApprovalTemplate,
                subject: "CR Management System | Pending Division Head Approval",
                logTag: "DivisionHeadAssigned");
        }

        public async Task NotifyAssessmentAssignedAsync(int crId, int approvalId, int assignedToUserId)
        {
            await NotifyStepAssignedAsync(
                crId, approvalId, assignedToUserId,
                stepKey: AssessmentNotifyStepKey,
                templateName: AssessmentTemplate,
                subject: "CR Management System | Developer Documentation Assigned",
                logTag: "AssessmentAssigned");
        }

        public async Task NotifyTesterAssignedAsync(int crId, int approvalId, int assignedToUserId)
        {
            await NotifyStepAssignedAsync(
                crId, approvalId, assignedToUserId,
                stepKey: TesterNotifyStepKey,
                templateName: TesterTemplate,
                subject: "CR Management System | Testing Assigned",
                logTag: "TesterAssigned");
        }

        public async Task NotifySecurityAssignedAsync(int crId, int approvalId, int assignedToUserId)
        {
            await NotifyStepAssignedAsync(
                crId, approvalId, assignedToUserId,
                stepKey: SecurityNotifyStepKey,
                templateName: SecurityTemplate,
                subject: "CR Management System | IS Security Approval Required",
                logTag: "SecurityAssigned");
        }

        /// <summary>
        /// Notifies the Division Head when a Division Head Security Approval
        /// (StepID = 20, StepName = "Division Head Security Approval") is assigned to them.
        /// </summary>
        public async Task NotifyDivisionHeadSecurityApprovalAssignedAsync(int crId, int approvalId, int assignedToUserId)
        {
            await NotifyStepAssignedAsync(
                crId, approvalId, assignedToUserId,
                stepKey: DivisionHeadSecurityApprovalStepID,
                templateName: DivisionHeadSecurityApprovalTemplate,
                subject: "CR Management System | Pending Division Head Security Approval",
                logTag: "DivisionHeadSecurityAssigned");
        }

        private async Task NotifyStepAssignedAsync(
            int crId,
            int approvalId,
            int assignedToUserId,
            int stepKey,
            string templateName,
            string subject,
            string logTag)
        {
            try
            {
                if (crId <= 0 || approvalId <= 0 || assignedToUserId <= 0)
                {
                    Console.WriteLine($"[{logTag}] Invalid arguments CRID={crId}, ApprovalID={approvalId}, AssignedTo={assignedToUserId}. Skipping.");
                    return;
                }

                var assignedToUserName = assignedToUserId.ToString();

                // 1. Resolve the ChangeRequest row
                var cr = GetChangeRequests(new List<int> { crId }).Values.FirstOrDefault();
                if (cr == null)
                {
                    Console.WriteLine($"[{logTag}] No ChangeRequest found for CRID={crId}. Skipping.");
                    return;
                }

                // 2. Resolve requester + assignee together
                var userNames = new List<string> { assignedToUserName };
                if (!string.IsNullOrWhiteSpace(cr.UserName))
                    userNames.Add(cr.UserName);

                var userLookup = GetUsers(userNames.Distinct(StringComparer.OrdinalIgnoreCase).ToList());

                if (!userLookup.TryGetValue(assignedToUserName, out var assigneeUser) || string.IsNullOrWhiteSpace(assigneeUser.Email))
                {
                    Console.WriteLine($"[{logTag}] No email found for AssignedTo UserName={assignedToUserName} (CRID={crId}, ApprovalID={approvalId}). Skipping.");
                    return;
                }

                // 3. Dedup against EmailNotification (reuse the same mechanism SendReminder1 uses)
                var alreadyNotified = GetAlreadyNotified(new List<int> { crId });
                if (alreadyNotified.Contains((crId, stepKey, assignedToUserId)))
                {
                    Console.WriteLine($"[{logTag}] Already notified for CRID={crId}, ApprovalID={approvalId}. Skipping.");
                    return;
                }

                // 4. Populate display fields the template expects
                var priorityLookup = GetPriorities();
                var moduleLookup = GetModules();
                var divisionLookup = GetDivisions();

                cr.Division = divisionLookup.TryGetValue(cr.DivisionID, out var divName) ? divName : "-";
                cr.Module = moduleLookup.TryGetValue(cr.ModuleID, out var modName) ? modName : "-";
                cr.Priority = priorityLookup.TryGetValue(cr.PriorityID, out var prioName) ? prioName : "-";

                cr.RequestedBy = (!string.IsNullOrWhiteSpace(cr.UserName) && userLookup.TryGetValue(cr.UserName, out var requesterUser))
                    ? $"{cr.UserName} - {requesterUser.FullName}"
                    : cr.UserName ?? "-";

                var request = new EmailRequest
                {
                    To = assigneeUser.Email,
                    Subject = subject,
                    TemplateName = templateName,
                    Model = approvalId,
                    CrModel = cr
                };

                await _emailService.SendAsync(request);
                InsertEmailNotification(crId, assignedToUserId, stepKey, assigneeUser.Email);

                Console.WriteLine($"[{logTag}] Email sent OK for CRID={crId}, ApprovalID={approvalId}");
            }
            catch (Exception ex)
            {
                // Swallow intentionally: this is a best-effort notification and must
                // never fail the caller's own operation (e.g. CR approval).
                Console.WriteLine($"[{logTag}] FAILED for CRID={crId}, ApprovalID={approvalId}: {ex}");
            }
        }

        private Dictionary<string, UserInfo> GetUsers(List<string> userNames)
        {
            var result = new Dictionary<string, UserInfo>(StringComparer.OrdinalIgnoreCase);
            if (!userNames.Any()) return result;

            var userQuery = @"
                SELECT [UserName], [FirstName], [LastName], [Email]
                FROM [UserManagementRevamp].[dbo].[Users]
                WHERE [UserName] IN @UserNames
                  AND [IsActive] = 1";

            var userParams = new DynamicParameters();
            userParams.Add("@UserNames", userNames);

            var usersTable = _connectionService.ReturnWithPara2(userQuery, userParams);

            foreach (DataRow row in usersTable.Rows)
            {
                var userName = row["UserName"]?.ToString();
                if (string.IsNullOrEmpty(userName) || result.ContainsKey(userName)) continue;

                var firstName = row["FirstName"]?.ToString() ?? "";
                var lastName = row["LastName"]?.ToString() ?? "";

                result.Add(userName, new UserInfo
                {
                    UserName = userName,
                    FullName = $"{firstName} {lastName}".Trim(),
                    Email = row["Email"]?.ToString()
                });
            }

            return result;
        }


        private Dictionary<int, ChangeRequest> GetChangeRequests(List<int> crIds)
        {
            var result = new Dictionary<int, ChangeRequest>();
            if (!crIds.Any()) return result;

            var query = @"
                SELECT [CRID]
                      ,[CRNumber]
                      ,[ChangeTitle]
                      ,[DivisionID]
                      ,[ModuleID]
                      ,[PriorityID]
                      ,[RequestedDate]
                      ,[RequesterUserName] AS [UserName]
                FROM [CRManagementDB].[dbo].[ChangeRequest]
                WHERE [CRID] IN @CRIds
                  AND [Active] = 1";

            var queryParams = new DynamicParameters();
            queryParams.Add("@CRIds", crIds);

            var rows = _connectionService.Query<ChangeRequest>(query, queryParams);

            foreach (var cr in rows)
            {
                if (!result.ContainsKey(cr.CRID))
                {
                    result.Add(cr.CRID, cr);
                }
            }

            return result;
        }

        /// <summary>
        /// Loads all active Priority rows, keyed by PriorityID.
        /// Small reference table — fine to load in full each run.
        /// </summary>
        private Dictionary<int, string> GetPriorities()
        {
            var result = new Dictionary<int, string>();

            var query = @"
                SELECT [PriorityID], [PriorityName]
                FROM [CRManagementDB].[dbo].[Priority]
                WHERE [Active] = 1";

            var table = _connectionService.ReturnWithPara(query, new DynamicParameters());

            foreach (DataRow row in table.Rows)
            {
                var id = Convert.ToInt32(row["PriorityID"]);
                if (!result.ContainsKey(id))
                {
                    result.Add(id, row["PriorityName"]?.ToString());
                }
            }

            return result;
        }

        private Dictionary<int, string> GetModules()
        {
            var result = new Dictionary<int, string>();

            var query = @"
                SELECT [ModuleID], [ModuleName]
                FROM [CRManagementDB].[dbo].[Module]
                WHERE [Active] = 1";

            var table = _connectionService.ReturnWithPara(query, new DynamicParameters());

            foreach (DataRow row in table.Rows)
            {
                var id = Convert.ToInt32(row["ModuleID"]);
                if (!result.ContainsKey(id))
                {
                    result.Add(id, row["ModuleName"]?.ToString());
                }
            }

            return result;
        }

        private Dictionary<int, string> GetDivisions()
        {
            var result = new Dictionary<int, string>();

            var query = @"
                SELECT [DivisionID], [DivisionName]
                FROM [CRManagementDB].[dbo].[Division]
                WHERE [Active] = 1";

            var table = _connectionService.ReturnWithPara(query, new DynamicParameters());

            foreach (DataRow row in table.Rows)
            {
                var id = Convert.ToInt32(row["DivisionID"]);
                if (!result.ContainsKey(id))
                {
                    result.Add(id, row["DivisionName"]?.ToString());
                }
            }

            return result;
        }


        private HashSet<(int CRID, int StepID, int AssignedTo)>
            GetAlreadyNotified(List<int> crIds)
        {
            var result = new HashSet<(int, int, int)>();

            if (crIds == null || !crIds.Any())
                return result;

            var query = @"
                SELECT CRID, StepID, EmpNo
                FROM CRManagementDB.dbo.EmailNotification
                WHERE CRID IN @CRIds
                  AND Active = 1
                  AND (
                        NotificationType = 'ApprovalNotification'
                        OR NotificationType IS NULL
                      )";

            var parameters = new DynamicParameters();
            parameters.Add("@CRIds", crIds);

            var table = _connectionService.ReturnWithPara(
                query, parameters);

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



        private void InsertEmailNotification(
            int crId,
            int empNo,
            int stepId,
            string emailTo,
            string notificationType = "ApprovalNotification")
        {
            var insertQuery = @"
                INSERT INTO CRManagementDB.dbo.EmailNotification
                (
                    CRID,
                    EmpNo,
                    EmailTo,
                    SentDate,
                    StepID,
                    NotificationType,
                    Active
                )
                VALUES
                (
                    @CRID,
                    @EmpNo,
                    @EmailTo,
                    @SentDate,
                    @StepID,
                    @NotificationType,
                    1
                )";

            var parameters = new DynamicParameters();

            parameters.Add("@CRID", crId);
            parameters.Add("@EmpNo", empNo);
            parameters.Add("@EmailTo", emailTo);
            parameters.Add("@SentDate", DateTime.Now);
            parameters.Add("@StepID", stepId);
            parameters.Add("@NotificationType", notificationType);

            _connectionService.ExecuteWithPara(
                insertQuery, parameters);
        }

    }
}