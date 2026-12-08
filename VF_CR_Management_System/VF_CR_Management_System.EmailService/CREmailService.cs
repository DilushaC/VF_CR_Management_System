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

        /// <summary>
        /// Represents one pending approval row.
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
        }

        /// <summary>
        /// A UserManagementRevamp.Users row we care about for email building:
        /// UserName (the numeric-looking login id that Approval/ChangeRequest
        /// reference), display name, and Email.
        /// </summary>
        private class UserInfo
        {
            public string UserName { get; set; }
            public string FullName { get; set; }
            public string Email { get; set; }
        }

        /// <summary>
        /// Maps Approval.StepID to the Razor template that should be used for that step's
        /// reminder email. Fill in / adjust the remaining steps as needed.
        /// </summary>
        private static readonly Dictionary<int, string> StepTemplateMap = new Dictionary<int, string>
        {
            { 1, "DivisionHeadApproval" },
            { 4,  "DeveloperDocumentation" },
            { 10, "TesterAssignment" },
            // { 4, "..." },
            // TODO: add the rest of the StepID -> TemplateName mappings here
        };

        // StepID for the Division Head approval step, and the template used
        // when that step is rejected (IsApproved = 0). The rejection email
        // goes to AssignedBy (the person who assigned the approval), not
        // AssignedTo (the approver who rejected it).
        private const int DivisionHeadStepID = 1;
        private const string DivisionHeadApprovalTemplate = "DivisionHeadApproval";
        private const string DivisionHeadRejectionTemplate = "DivisionHeadRejection";

        // Sentinel "StepID" values used only as the dedup key in EmailNotification
        // for the two "approve CR" notifications below (StepOrder 2 = Assessment,
        // StepOrder 3 = Testing). These are NOT real WorkflowStep.StepID values —
        // those vary per workflow — they just need to be stable and not collide
        // with DivisionHeadStepID (1) or any other sentinel in this class.
        private const int AssessmentNotifyStepKey = 1002;
        private const int TesterNotifyStepKey = 1003;

        private const string AssessmentTemplate = "DeveloperDocumentation";
        private const string TesterTemplate = "TesterAssignment"; // rename to match your actual .cshtml file name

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

        /// <summary>
        /// Handles Step 1 (Division Head) rejections: for every Approval row where
        /// StepID = 1 and IsApproved = 0, sends the "DivisionHeadRejection" template
        /// to the AssignedBy user (the person who assigned/raised the approval),
        /// NOT the AssignedTo user (who is the one who rejected it).
        /// </summary>
        public async Task SendRejectionNotification1()
        {
            var approvalQuery = @"
                SELECT [ApprovalID]
                      ,[CRID]
                      ,[StepID]
                      ,[AssignedBy]
                      ,[AssignedTo]
                      ,[AssignedDate]
                      ,[TargetDate]
                FROM [CRManagementDB].[dbo].[Approval]
                WHERE [StepID] = @StepID
                  AND [IsApproved] = 0";

            var approvalParams = new DynamicParameters();
            approvalParams.Add("@StepID", DivisionHeadStepID);

            var approvalTable = _connectionService.ReturnWithPara(approvalQuery, approvalParams);

            Console.WriteLine($"[Rejection] Raw rows returned for StepID={DivisionHeadStepID}, IsApproved=0: {approvalTable.Rows.Count}");

            var allRejected = approvalTable.AsEnumerable().Select(row => new PendingApprovalRow
            {
                ApprovalID = Convert.ToInt32(row["ApprovalID"]),
                CRID = Convert.ToInt32(row["CRID"]),
                StepID = Convert.ToInt32(row["StepID"]),
                AssignedBy = row["AssignedBy"] == DBNull.Value ? 0 : Convert.ToInt32(row["AssignedBy"]),
                AssignedTo = Convert.ToInt32(row["AssignedTo"]),
                AssignedDate = row["AssignedDate"] == DBNull.Value ? (DateTime?)null : Convert.ToDateTime(row["AssignedDate"]),
                TargetDate = row["TargetDate"] == DBNull.Value ? (DateTime?)null : Convert.ToDateTime(row["TargetDate"])
            }).ToList();

            foreach (var a in allRejected)
                Console.WriteLine($"[Rejection] Found ApprovalID={a.ApprovalID}, CRID={a.CRID}, AssignedBy={a.AssignedBy}");

            var rejectedApprovals = allRejected.Where(a => a.AssignedBy > 0).ToList();

            Console.WriteLine($"[Rejection] Rows with AssignedBy > 0: {rejectedApprovals.Count}");

            if (!rejectedApprovals.Any())
            {
                Console.WriteLine("No rejected Step 1 approvals found (or none have a valid AssignedBy).");
                return;
            }

            var alreadyNotified = GetAlreadyNotified(rejectedApprovals.Select(p => p.CRID).Distinct().ToList());

            foreach (var a in rejectedApprovals)
            {
                var isDup = alreadyNotified.Contains((a.CRID, a.StepID, a.AssignedBy));
                Console.WriteLine($"[Rejection] ApprovalID={a.ApprovalID} already notified? {isDup}");
            }

            rejectedApprovals = rejectedApprovals
                .Where(p => !alreadyNotified.Contains((p.CRID, p.StepID, p.AssignedBy)))
                .ToList();

            Console.WriteLine($"[Rejection] Rows remaining after dedup: {rejectedApprovals.Count}");

            if (!rejectedApprovals.Any())
            {
                Console.WriteLine("All rejected Step 1 approvals already notified.");
                return;
            }

            var crIds = rejectedApprovals.Select(p => p.CRID).Distinct().ToList();
            var crLookup = GetChangeRequests(crIds);

            var priorityLookup = GetPriorities();
            var moduleLookup = GetModules();
            var divisionLookup = GetDivisions();

            var assignedByUserNames = rejectedApprovals.Select(p => p.AssignedBy.ToString());
            var assignedToUserNames = rejectedApprovals.Select(p => p.AssignedTo.ToString());
            var requesterUserNames = crLookup.Values
                .Select(cr => cr.UserName)
                .Where(u => !string.IsNullOrWhiteSpace(u));

            var allUserNames = assignedByUserNames
                .Union(assignedToUserNames, StringComparer.OrdinalIgnoreCase)
                .Union(requesterUserNames, StringComparer.OrdinalIgnoreCase)
                .ToList();
            var userLookup = GetUsers(allUserNames);

            Console.WriteLine($"[Rejection] UserNames queried: {string.Join(", ", allUserNames)}");
            Console.WriteLine($"[Rejection] UserNames matched in Users table: {string.Join(", ", userLookup.Keys)}");

            foreach (var approval in rejectedApprovals)
            {
                var assignedByUserName = approval.AssignedBy.ToString();

                if (!userLookup.TryGetValue(assignedByUserName, out var assignedByUser) || string.IsNullOrWhiteSpace(assignedByUser.Email))
                {
                    Console.WriteLine($"[Rejection] No email found for AssignedBy UserName={assignedByUserName} (ApprovalID={approval.ApprovalID}). Skipping.");
                    continue;
                }

                if (!crLookup.TryGetValue(approval.CRID, out var cr))
                {
                    Console.WriteLine($"[Rejection] No ChangeRequest row found for CRID={approval.CRID} (ApprovalID={approval.ApprovalID}). Skipping.");
                    continue;
                }

                cr.Division = divisionLookup.TryGetValue(cr.DivisionID, out var divName) ? divName : "-";
                cr.Module = moduleLookup.TryGetValue(cr.ModuleID, out var modName) ? modName : "-";
                cr.Priority = priorityLookup.TryGetValue(cr.PriorityID, out var prioName) ? prioName : "-";

                if (!string.IsNullOrWhiteSpace(cr.UserName) && userLookup.TryGetValue(cr.UserName, out var requesterUser))
                {
                    cr.RequestedBy = $"{cr.UserName} - {requesterUser.FullName}";
                }
                else
                {
                    cr.RequestedBy = cr.UserName ?? "-";
                }

                var assignedToUserName = approval.AssignedTo.ToString();
                cr.ApproverUserName = userLookup.TryGetValue(assignedToUserName, out var rejecterUser)
                    ? $"{assignedToUserName} - {rejecterUser.FullName}"
                    : assignedToUserName;

                var request = new EmailRequest
                {
                    To = assignedByUser.Email,
                    Subject = "CR Management System | Division Head Rejection",
                    TemplateName = DivisionHeadRejectionTemplate,
                    Model = approval.CRID,
                    CrModel = cr
                };

                Console.WriteLine($"[Rejection] Attempting to send to {assignedByUser.Email} for ApprovalID={approval.ApprovalID}");

                try
                {
                    await _emailService.SendAsync(request);
                    Console.WriteLine($"[Rejection] Email sent OK for ApprovalID={approval.ApprovalID}");

                    InsertEmailNotification(approval.CRID, approval.AssignedBy, approval.StepID, assignedByUser.Email);
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[Rejection] FAILED to send for ApprovalID={approval.ApprovalID}: {ex}");
                }
            }
        }

        /// <summary>
        /// Sends an immediate "Division Head Approval" notification to the user who
        /// was just assigned the approval (AssignedTo), for one specific ApprovalID.
        /// Call this right after the Approval row for the Division Head Approval
        /// step (StepID = DivisionHeadStepID) is inserted. Never throws — any
        /// failure is logged and swallowed so it cannot roll back or fail the
        /// caller's own transaction (CR creation, approval action, etc.).
        /// </summary>
        public async Task NotifyDivisionHeadApprovalAssignedAsync(int crId, int approvalId, int assignedToUserId)
        {
            await NotifyStepAssignedAsync(
                crId, approvalId, assignedToUserId,
                stepKey: DivisionHeadStepID,
                templateName: DivisionHeadApprovalTemplate,
                subject: "CR Management System | Pending Division Head Approval",
                logTag: "DivisionHeadAssigned");
        }

        /// <summary>
        /// Sends a "Developer Documentation" notification to the user assigned to
        /// StepOrder 2 (the assessment step) right after a CR is approved by the
        /// Division Head. Best-effort: never throws.
        /// </summary>
        public async Task NotifyAssessmentAssignedAsync(int crId, int approvalId, int assignedToUserId)
        {
            await NotifyStepAssignedAsync(
                crId, approvalId, assignedToUserId,
                stepKey: AssessmentNotifyStepKey,
                templateName: AssessmentTemplate,
                subject: "CR Management System | Developer Documentation Assigned",
                logTag: "AssessmentAssigned");
        }

        /// <summary>
        /// Sends a "Tester Assignment" notification to the user assigned to
        /// StepOrder 3 (the testing step) right after a CR is approved by the
        /// Division Head. Best-effort: never throws.
        /// </summary>
        public async Task NotifyTesterAssignedAsync(int crId, int approvalId, int assignedToUserId)
        {
            await NotifyStepAssignedAsync(
                crId, approvalId, assignedToUserId,
                stepKey: TesterNotifyStepKey,
                templateName: TesterTemplate,
                subject: "CR Management System | Testing Assigned",
                logTag: "TesterAssigned");
        }

        /// <summary>
        /// Shared "you've just been assigned a step" notifier used by
        /// NotifyDivisionHeadApprovalAssignedAsync, NotifyAssessmentAssignedAsync and
        /// NotifyTesterAssignedAsync. Never throws — any failure is logged and
        /// swallowed so it cannot roll back or fail the caller's own transaction
        /// (CR creation, approval action, etc.).
        /// stepKey is used only as the EmailNotification dedup key (CRID, StepID,
        /// EmpNo) — it does not have to match a real WorkflowStep.StepID, since the
        /// caller already resolved the right step/assignee before calling in.
        /// </summary>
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

            // NOTE: the actual table column is [RequesterUserName], not [UserName].
            // The C# ChangeRequest model's property is called UserName, so we alias
            // the column here to match it for Dapper's mapping.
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

        /// <summary>
        /// Loads all active Module rows, keyed by ModuleID.
        /// </summary>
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

        /// <summary>
        /// Loads all active Division rows, keyed by DivisionID.
        /// </summary>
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

        /// <summary>
        /// Returns the set of (CRID, StepID, EmpNo) combinations already
        /// present in EmailNotification, so SendReminder1 / SendRejectionNotification1 /
        /// NotifyDivisionHeadApprovalAssignedAsync / NotifyAssessmentAssignedAsync /
        /// NotifyTesterAssignedAsync don't re-send duplicates. EmpNo stores whichever
        /// UserName the notification was actually sent to (AssignedTo for
        /// reminders/assignment, AssignedBy for rejections).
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
        /// Logs the sent notification into EmailNotification so a later run of this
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