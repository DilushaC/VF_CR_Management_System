using Dapper;
using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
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
        private readonly _ConnectionService _connectionService;
        private readonly ADAuthentication _aDAuthentication;

        public CREmailService(
            VF_CR_Management_System.Business.EmailHandler.IEmailService emailService,
            ADAuthentication aDAuthentication,
            _ConnectionService connectionService)
        {
            _emailService = emailService;
            _aDAuthentication = aDAuthentication;
            _connectionService = connectionService;
        }

        // ---------------------------------------------------------
        // MODELS
        // ---------------------------------------------------------

        private class PendingApprovalRow
        {
            public int ApprovalID { get; set; }
            public int CRID { get; set; }
            public int StepID { get; set; }
            public int StepOrder { get; set; }
            public int AssignedBy { get; set; }
            public int AssignedTo { get; set; }
            public DateTime? AssignedDate { get; set; }
            public DateTime? TargetDate { get; set; }
        }

        private class TesterAssignmentNotificationRow
        {
            public int ApprovalID { get; set; }
            public int CRID { get; set; }
            public int TestingStepID { get; set; }
            public int DeveloperImplementationStepID { get; set; }
            public int TesterAssignedTo { get; set; }
            public DateTime? ApprovalDate { get; set; }
        }

        private class TestingPassedRow
        {
            public int ApprovalID { get; set; }
            public int CRID { get; set; }
            public int StepID { get; set; }
            public int DivisionHeadAssignedTo { get; set; }
            public DateTime? ApprovalDate { get; set; }
        }

        private class TestingFailedRow
        {
            public int ApprovalID { get; set; }
            public int CRID { get; set; }
            public int TestingStepID { get; set; }
            public int? TesterAssignedTo { get; set; }
            public int? DeveloperImplementationAssignedTo { get; set; }
            public string Comments { get; set; }
            public DateTime? ApprovalDate { get; set; }
        }

        private class SecurityRejectionRow
        {
            public int ApprovalID { get; set; }
            public int CRID { get; set; }
            public int SecurityStepID { get; set; }
            public int DeveloperAssignedTo { get; set; }
            public string Comments { get; set; }
            public DateTime? ApprovalDate { get; set; }
        }

        private class FinalApprovalRow
        {
            public int ApprovalID { get; set; }
            public int FinalApprovalApprovalID { get; set; }
            public int CRID { get; set; }
            public int FinalApprovalStepID { get; set; }
            public int FinalApproverAssignedTo { get; set; }
        }

        private class ApprovalForLiveRow
        {
            public int ApprovalID { get; set; }
            public int CRID { get; set; }
            public int FinalApprovalStepID { get; set; }
            public int DeveloperAssignedTo { get; set; }
            public DateTime? ApprovalDate { get; set; }
        }

        private class ReleaseClosureRow
        {
            public int ApprovalID { get; set; }
            public int CRID { get; set; }
            public int ReleaseClosureStepID { get; set; }
            public DateTime? ApprovalDate { get; set; }
        }

        private class CompletionRecipientRow
        {
            public int CRID { get; set; }
            public int EmpNo { get; set; }
        }

        private class UserInfo
        {
            public string UserName { get; set; }
            public string FullName { get; set; }
            public string Email { get; set; }
        }

        // ---------------------------------------------------------
        // WORKFLOW STEP ORDERS
        // ---------------------------------------------------------

        private const int DivisionHeadStepOrder = 1;
        private const int DeveloperDocumentationStepOrder = 2;
        private const int TestingStepOrder = 3;
        private const int DivisionHeadDocumentationStepOrder = 4;
        private const int SecurityStepOrder = 5;
        private const int DivisionHeadSecurityStepOrder = 6;
        private const int DeveloperImplementationStepOrder = 7;
        private const int DivisionHeadTestingStepOrder = 8;
        private const int FinalApprovalStepOrder = 9;
        private const int ReleaseClosureStepOrder = 10;

        private const int WorkflowID = 3;

        private static readonly Dictionary<int, string> StepTemplateMap =
            new Dictionary<int, string>
            {
                { 1, "DivisionHeadApproval" },
                { 2, "DeveloperDocumentation" },
                { 3, "TesterAssignment" },
                { 4, "DivisionHeadDevDocsApproval" },
                { 5, "ISOfficerApprovalRequest" },
                { 6, "DivisionHeadSecurityApproval" },
                { 7, "DeveloperImplementationApproval" }
            };

        private const string DivisionHeadApprovalTemplate = "DivisionHeadApproval";
        private const string DivisionHeadRejectionTemplate = "DivisionHeadRejection";
        private const string ISOfficerRejectionTemplate = "ISOfficerRejection";
        private const string AssessmentTemplate = "DeveloperDocumentation";
        private const string TesterTemplate = "TesterAssignment";
        private const string TestingPassedTemplate = "TestingPassed";
        private const string TestingFailedTemplate = "TestingFailed";
        private const string SecurityTemplate = "ISOfficerApprovalRequest";
        private const string DivisionHeadSecurityApprovalTemplate = "DivisionHeadSecurityApproval";
        private const string DeveloperImplementationApprovalTemplate = "DeveloperImplementationApproval";
        private const string HODFinalApprovalTemplate = "FinalApproval";
        private const string ApprovalForLiveTemplate = "ApprovalForLive";
        private const string SuccessfullyDeployedTemplate = "ReleaseClosure";

        // ---------------------------------------------------------
        // 1. PENDING APPROVAL REMINDERS
        // ---------------------------------------------------------
        public async Task SendReminder1()
        {
            try
            {
                Console.WriteLine("[Reminder] Starting reminder process.");

                // All normal workflow steps are notified while their own
                // approval is pending (IsApproved IS NULL).
                // Step 3 (Testing) is notified only after the latest active
                // Step 7 (Developer Implementation) approval is approved.
                var query = @"
                    SELECT
                        a.ApprovalID,
                        a.CRID,
                        a.StepID,
                        ws.StepOrder,
                        a.AssignedBy,
                        a.AssignedTo,
                        a.AssignedDate,
                        a.TargetDate
                    FROM CRManagementDB.dbo.Approval a
                    INNER JOIN CRManagementDB.dbo.WorkflowStep ws
                        ON ws.StepID = a.StepID
                    OUTER APPLY
                    (
                        SELECT TOP 1
                            devApproval.IsApproved
                        FROM CRManagementDB.dbo.Approval devApproval
                        INNER JOIN CRManagementDB.dbo.WorkflowStep devStep
                            ON devStep.StepID = devApproval.StepID
                        WHERE devApproval.CRID = a.CRID
                          AND devStep.StepOrder = @DeveloperImplementationStepOrder
                          AND devStep.WorkflowID = @WorkflowID
                          AND devStep.Active = 1
                          AND devApproval.Active = 1
                        ORDER BY
                            devApproval.AssignedDate DESC,
                            devApproval.ApprovalID DESC
                    ) latestDeveloperApproval
                    WHERE a.IsApproved IS NULL
                      AND a.Active = 1
                      AND ws.Active = 1
                      AND ws.WorkflowID = @WorkflowID
                      AND a.AssignedTo IS NOT NULL
                      AND a.AssignedTo > 0
                      AND
                      (
                          ws.StepOrder <> @TestingStepOrder
                          OR latestDeveloperApproval.IsApproved = 1
                      )";

                var parameters = new DynamicParameters();
                parameters.Add("@WorkflowID", WorkflowID);
                parameters.Add("@TestingStepOrder", TestingStepOrder);
                parameters.Add(
                    "@DeveloperImplementationStepOrder",
                    DeveloperImplementationStepOrder);

                var table = _connectionService.ReturnWithPara(query, parameters);

                var pendingApprovals = table.AsEnumerable()
                    .Select(row => new PendingApprovalRow
                    {
                        ApprovalID = Convert.ToInt32(row["ApprovalID"]),
                        CRID = Convert.ToInt32(row["CRID"]),
                        StepID = Convert.ToInt32(row["StepID"]),
                        StepOrder = Convert.ToInt32(row["StepOrder"]),
                        AssignedBy = row["AssignedBy"] == DBNull.Value
                            ? 0 : Convert.ToInt32(row["AssignedBy"]),
                        AssignedTo = Convert.ToInt32(row["AssignedTo"]),
                        AssignedDate = row["AssignedDate"] == DBNull.Value
                            ? (DateTime?)null
                            : Convert.ToDateTime(row["AssignedDate"]),
                        TargetDate = row["TargetDate"] == DBNull.Value
                            ? (DateTime?)null
                            : Convert.ToDateTime(row["TargetDate"])
                    })
                    .ToList();

                Console.WriteLine(
                    $"[Reminder] Eligible pending approvals found: {pendingApprovals.Count}");

                if (!pendingApprovals.Any())
                    return;

                var alreadyNotified = GetAlreadyNotified(
                    pendingApprovals.Select(x => x.CRID).Distinct().ToList());

                pendingApprovals = pendingApprovals
                    .Where(x => StepTemplateMap.ContainsKey(x.StepOrder))
                    .Where(x => !alreadyNotified.Contains(
                        (x.CRID, x.StepOrder, x.AssignedTo)))
                    .ToList();

                if (!pendingApprovals.Any())
                {
                    Console.WriteLine("[Reminder] No new notifications to send.");
                    return;
                }

                var crIds = pendingApprovals
                    .Select(x => x.CRID)
                    .Distinct()
                    .ToList();

                var crLookup = GetChangeRequests(crIds);
                var priorityLookup = GetPriorities();
                var moduleLookup = GetModules();
                var divisionLookup = GetDivisions();

                var allUserNames = pendingApprovals
                    .Select(x => x.AssignedTo.ToString())
                    .Union(
                        crLookup.Values
                            .Select(x => x.UserName)
                            .Where(x => !string.IsNullOrWhiteSpace(x)),
                        StringComparer.OrdinalIgnoreCase)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                var userLookup = GetUsers(allUserNames);

                foreach (var approval in pendingApprovals)
                {
                    try
                    {
                        var assignedToUserName = approval.AssignedTo.ToString();

                        if (!userLookup.TryGetValue(
                                assignedToUserName, out var assigneeUser) ||
                            string.IsNullOrWhiteSpace(assigneeUser.Email))
                        {
                            Console.WriteLine(
                                $"[Reminder] User/email not found: {assignedToUserName}");
                            continue;
                        }

                        if (!crLookup.TryGetValue(approval.CRID, out var cr))
                        {
                            Console.WriteLine(
                                $"[Reminder] Change Request not found: {approval.CRID}");
                            continue;
                        }

                        PopulateChangeRequest(
                            cr, userLookup, priorityLookup,
                            moduleLookup, divisionLookup);

                        cr.ApproverUserName = GetRecipientName(
                            approval.AssignedTo, userLookup);

                        if (!IsApprovalStillPending(
                                approval.ApprovalID,
                                approval.CRID,
                                approval.AssignedTo,
                                approval.StepOrder))
                        {
                            Console.WriteLine(
                                $"[Reminder] Approval is no longer pending; skipped. ApprovalID={approval.ApprovalID}");
                            continue;
                        }

                        List<string> ccEmails = new List<string>
                        {
                           "dilushac@vallibelfinance.com",
                           "kasunperera@vallibelfinance.com",
                           "nipunish@vallibelfinance.com"
                        };

                        var request = new EmailRequest
                        {
                            To = assigneeUser.Email,
                            ccEmailsModel = ccEmails,
                            Subject = GetApprovalEmailSubject(approval.StepOrder),
                            TemplateName = StepTemplateMap[approval.StepOrder],
                            Model = approval.CRID,
                            CrModel = cr
                        };

                        await _emailService.SendAsync(request);

                        InsertEmailNotification(
                            approval.CRID,
                            approval.AssignedTo,
                            approval.StepID,
                            assigneeUser.Email,
                            "ApprovalNotification");

                        Console.WriteLine(
                            $"[Reminder] Email sent. CRID={approval.CRID}, " +
                            $"ApprovalID={approval.ApprovalID}, " +
                            $"StepOrder={approval.StepOrder}, To={assigneeUser.Email}");
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine(
                            $"[Reminder] Failed for ApprovalID={approval.ApprovalID}: {ex}");
                    }
                }

                Console.WriteLine("[Reminder] Process completed.");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[Reminder] General error: {ex}");
            }
        }

        private string GetApprovalEmailSubject(int stepOrder)
        {
            switch (stepOrder)
            {
                case DivisionHeadStepOrder:
                    return "CR Management System | Pending Division Head Approval - Reminder !";

                case DeveloperDocumentationStepOrder:
                    return "CR Management System | Developer Documentation Assigned - Reminder !";

                case TestingStepOrder:
                    return "CR Management System | Testing Assigned - Reminder !";

                case DivisionHeadDocumentationStepOrder:
                    return "CR Management System | Pending Division Head Documentation Approval - Reminder !";

                case SecurityStepOrder:
                    return "CR Management System | IS Security Approval Required - Reminder !";

                case DivisionHeadSecurityStepOrder:
                    return "CR Management System | Pending Division Head Security Approval - Reminder !";

                case DeveloperImplementationStepOrder:
                    return "CR Management System | Development Approved - Implementation Required - Reminder !";

                default:
                    return "CR Management System | Pending Action Reminder - Reminder !";
            }
        }

        // ---------------------------------------------------------
        // 2. TESTING PASSED
        // Trigger: Step 3 approved
        // Recipient: Latest Step 1 AssignedTo
        // ---------------------------------------------------------

        public async Task SendTestingPassedNotification()
        {
            Console.WriteLine("[TestingPassed] Disabled: Option 1 permits emails only for pending approvals (IsApproved IS NULL).");
            await Task.CompletedTask;
        }

        // ---------------------------------------------------------
        // 3. DIVISION HEAD REJECTION
        // Recipient: Step 1 AssignedBy
        // ---------------------------------------------------------

        public async Task SendRejectionNotification1()
        {
            Console.WriteLine("[DivisionHeadRejection] Disabled: Option 1 permits emails only for pending approvals (IsApproved IS NULL).");
            await Task.CompletedTask;
        }

        private async Task SendRequesterRejectionNotificationAsync(
            int stepOrder,
            string templateName,
            string subject,
            string notificationType)
        {
            Console.WriteLine("[RequesterRejection] Disabled: Option 1 permits emails only for pending approvals (IsApproved IS NULL).");
            await Task.CompletedTask;
        }

        // ---------------------------------------------------------
        // 4. IS SECURITY REJECTION
        // Trigger: Step 5 rejected
        // Recipient: Latest Step 2 AssignedTo
        // ---------------------------------------------------------

        public async Task SendISSecurityRejectionNotification()
        {
            Console.WriteLine("[ISSecurityRejection] Disabled: Option 1 permits emails only for pending approvals (IsApproved IS NULL).");
            await Task.CompletedTask;
        }

        // ---------------------------------------------------------
        // 5. TESTER ASSIGNMENT
        // Trigger: Step 7 approved
        // Recipient: Latest Step 3 AssignedTo
        // ---------------------------------------------------------

        public async Task SendTesterAssignmentNotification()
        {
            Console.WriteLine("[TesterAssignment] Delegating to the unified pending-approval notification process.");
            await SendReminder1();
        }

        // ---------------------------------------------------------
        // 6. TESTING FAILED
        // Trigger: Step 3 rejected
        // Recipient: Latest Step 7 AssignedTo ONLY
        // ---------------------------------------------------------

        public async Task SendTestingFailedNotification()
        {
            Console.WriteLine("[TestingFailed] Disabled: Option 1 permits emails only for pending approvals (IsApproved IS NULL).");
            await Task.CompletedTask;
        }

        // ---------------------------------------------------------
        // 7. FINAL APPROVAL REQUIRED
        // Trigger: Step 8 approved
        // Recipient: Step 9 AssignedTo
        // ---------------------------------------------------------

        public async Task SendFinalApprovalNotification()
        {
            try
            {
                Console.WriteLine("[FinalApproval] Starting notification process.");

                var query = @"
                    SELECT
                        divisionHeadApproval.ApprovalID,
                        divisionHeadApproval.CRID,
                        finalApproval.ApprovalID AS FinalApprovalApprovalID,
                        finalApproval.StepID AS FinalApprovalStepID,
                        finalApproval.AssignedTo AS FinalApproverAssignedTo
                    FROM CRManagementDB.dbo.Approval divisionHeadApproval
                    INNER JOIN CRManagementDB.dbo.WorkflowStep divisionHeadStep
                        ON divisionHeadStep.StepID = divisionHeadApproval.StepID
                    OUTER APPLY
                    (
                        SELECT TOP 1
                            finalApproval.AssignedTo,
                            finalApproval.ApprovalID,
                            finalApproval.StepID,
                            finalApproval.AssignedDate
                        FROM CRManagementDB.dbo.Approval finalApproval
                        INNER JOIN CRManagementDB.dbo.WorkflowStep finalStep
                            ON finalStep.StepID = finalApproval.StepID
                        WHERE finalApproval.CRID = divisionHeadApproval.CRID
                          AND finalStep.StepOrder = @FinalApprovalStepOrder
                          AND finalStep.WorkflowID = @WorkflowID
                          AND finalStep.Active = 1
                          AND finalApproval.Active = 1
                          AND finalApproval.IsApproved IS NULL
                          AND finalApproval.AssignedTo IS NOT NULL
                        ORDER BY
                            finalApproval.AssignedDate DESC,
                            finalApproval.ApprovalID DESC
                    ) finalApproval
                    WHERE divisionHeadStep.StepOrder = @DivisionHeadTestingStepOrder
                      AND divisionHeadStep.WorkflowID = @WorkflowID
                      AND divisionHeadStep.Active = 1
                      AND divisionHeadApproval.IsApproved = 1
                      AND divisionHeadApproval.Active = 1
                      AND finalApproval.AssignedTo IS NOT NULL";

                var parameters = new DynamicParameters();
                parameters.Add(
                    "@DivisionHeadTestingStepOrder",
                    DivisionHeadTestingStepOrder);
                parameters.Add(
                    "@FinalApprovalStepOrder",
                    FinalApprovalStepOrder);
                parameters.Add("@WorkflowID", WorkflowID);

                var table = _connectionService.ReturnWithPara(query, parameters);

                var finalApprovalRows = table.AsEnumerable()
                    .Select(row => new FinalApprovalRow
                    {
                        ApprovalID = Convert.ToInt32(row["ApprovalID"]),
                        FinalApprovalApprovalID = Convert.ToInt32(row["FinalApprovalApprovalID"]),
                        CRID = Convert.ToInt32(row["CRID"]),
                        FinalApprovalStepID = Convert.ToInt32(row["FinalApprovalStepID"]),
                        FinalApproverAssignedTo =
                            Convert.ToInt32(row["FinalApproverAssignedTo"])
                    })
                    .ToList();

                if (!finalApprovalRows.Any())
                    return;

                var crIds = finalApprovalRows
                    .Select(x => x.CRID)
                    .Distinct()
                    .ToList();

                var crLookup = GetChangeRequests(crIds);

                var allUserNames = finalApprovalRows
                    .Select(x => x.FinalApproverAssignedTo.ToString())
                    .Union(
                        crLookup.Values
                            .Select(x => x.UserName)
                            .Where(x => !string.IsNullOrWhiteSpace(x)),
                        StringComparer.OrdinalIgnoreCase)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                var userLookup = GetUsers(allUserNames);
                var priorityLookup = GetPriorities();
                var moduleLookup = GetModules();
                var divisionLookup = GetDivisions();

                foreach (var approval in finalApprovalRows)
                {
                    try
                    {
                        if (!crLookup.TryGetValue(approval.CRID, out var cr))
                            continue;

                        var finalApproverUserName =
                            approval.FinalApproverAssignedTo.ToString();

                        if (!userLookup.TryGetValue(
                                finalApproverUserName, out var finalApproverUser) ||
                            string.IsNullOrWhiteSpace(finalApproverUser.Email))
                        {
                            Console.WriteLine(
                                $"[FinalApproval] Final approver email not found: {finalApproverUserName}");
                            continue;
                        }

                        if (IsNotificationAlreadySent(
                                approval.CRID,
                                approval.FinalApproverAssignedTo,
                                approval.FinalApprovalStepID,
                                "ApprovalNotification"))
                        {
                            Console.WriteLine(
                                $"[FinalApproval] Already notified. CRID={approval.CRID}");
                            continue;
                        }

                        PopulateChangeRequest(
                            cr, userLookup, priorityLookup,
                            moduleLookup, divisionLookup);

                        cr.ApproverUserName = GetRecipientName(
                            approval.FinalApproverAssignedTo, userLookup);

                        if (!IsApprovalStillPending(
                                approval.FinalApprovalApprovalID,
                                approval.CRID,
                                approval.FinalApproverAssignedTo,
                                FinalApprovalStepOrder))
                        {
                            Console.WriteLine(
                                $"[FinalApproval] Final approval is no longer pending; skipped. ApprovalID={approval.FinalApprovalApprovalID}");
                            continue;
                        }

                        var emailRequest = new EmailRequest
                        {
                            To = finalApproverUser.Email,
                            Subject = "CR Management System | HOD Final Approval Required",
                            TemplateName = HODFinalApprovalTemplate,
                            Model = approval.CRID,
                            CrModel = cr
                        };

                        await _emailService.SendAsync(emailRequest);

                        InsertEmailNotification(
                            approval.CRID,
                            approval.FinalApproverAssignedTo,
                            approval.FinalApprovalStepID,
                            finalApproverUser.Email,
                            "ApprovalNotification");

                        Console.WriteLine(
                            $"[FinalApproval] Email sent. CRID={approval.CRID}, " +
                            $"To={finalApproverUser.Email}");
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine(
                            $"[FinalApproval] Error for ApprovalID={approval.ApprovalID}: {ex}");
                    }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[FinalApproval] General error: {ex}");
            }
        }

        // ---------------------------------------------------------
        // 8. APPROVAL FOR LIVE DEPLOYMENT
        // Trigger: Step 9 approved
        // Recipient: Latest Step 7 AssignedTo
        // ---------------------------------------------------------

        public async Task SendApprovalForLiveNotification()
        {
            Console.WriteLine("[ApprovalForLive] Disabled: Option 1 permits emails only for pending approvals (IsApproved IS NULL).");
            await Task.CompletedTask;
        }

        // ---------------------------------------------------------
        // 9. SUCCESSFULLY DEPLOYED
        // Trigger: Step 10 approved
        // Recipients: All distinct employees assigned to the CR
        // ---------------------------------------------------------

        public async Task SendSuccessfullyDeployedNotification()
        {
            Console.WriteLine("[SuccessfullyDeployed] Disabled: Option 1 permits emails only for pending approvals (IsApproved IS NULL).");
            await Task.CompletedTask;
        }

        // ---------------------------------------------------------
        // 10. IApprovalNotifier INTERFACE METHODS
        // ---------------------------------------------------------

        public async Task NotifyDivisionHeadApprovalAssignedAsync(
            int crId,
            int approvalId,
            int assignedToUserId)
        {
            await NotifyStepAssignedAsync(
                crId,
                approvalId,
                assignedToUserId,
                DivisionHeadStepOrder,
                DivisionHeadApprovalTemplate,
                "CR Management System | Pending Division Head Approval",
                "DivisionHeadAssigned");
        }

        public async Task NotifyAssessmentAssignedAsync(
            int crId,
            int approvalId,
            int assignedToUserId)
        {
            await NotifyStepAssignedAsync(
                crId,
                approvalId,
                assignedToUserId,
                DeveloperDocumentationStepOrder,
                AssessmentTemplate,
                "CR Management System | Developer Documentation Assigned",
                "AssessmentAssigned");
        }

        public async Task NotifyTesterAssignedAsync(
            int crId,
            int approvalId,
            int assignedToUserId)
        {
            await NotifyStepAssignedAsync(
                crId,
                approvalId,
                assignedToUserId,
                TestingStepOrder,
                TesterTemplate,
                "CR Management System | Testing Assignment",
                "TesterAssigned");
        }

        public async Task NotifySecurityAssignedAsync(
            int crId,
            int approvalId,
            int assignedToUserId)
        {
            await NotifyStepAssignedAsync(
                crId,
                approvalId,
                assignedToUserId,
                SecurityStepOrder,
                SecurityTemplate,
                "CR Management System | IS Security Approval Required",
                "SecurityAssigned");
        }

        // ---------------------------------------------------------
        // 11. ADDITIONAL ASSIGNED NOTIFICATION METHODS
        // These are class methods, not IApprovalNotifier members.
        // ---------------------------------------------------------

        public async Task NotifyDivisionHeadSecurityApprovalAssignedAsync(
            int crId,
            int approvalId,
            int assignedToUserId)
        {
            await NotifyStepAssignedAsync(
                crId,
                approvalId,
                assignedToUserId,
                DivisionHeadSecurityStepOrder,
                DivisionHeadSecurityApprovalTemplate,
                "CR Management System | Pending Division Head Security Approval",
                "DivisionHeadSecurityAssigned");
        }

        public async Task NotifyDeveloperImplementationAssignedAsync(
            int crId,
            int approvalId,
            int assignedToUserId)
        {
            await NotifyStepAssignedAsync(
                crId,
                approvalId,
                assignedToUserId,
                DeveloperImplementationStepOrder,
                DeveloperImplementationApprovalTemplate,
                "CR Management System | Development Approved - Implementation Required",
                "DeveloperImplementationAssigned");
        }

        // ---------------------------------------------------------
        // PENDING-APPROVAL SAFETY CHECKS
        // ---------------------------------------------------------

        private bool IsApprovalStillPending(
            int approvalId,
            int crId,
            int assignedTo,
            int stepOrder)
        {
            var query = @"
                SELECT COUNT(1)
                FROM CRManagementDB.dbo.Approval a
                INNER JOIN CRManagementDB.dbo.WorkflowStep ws
                    ON ws.StepID = a.StepID
                WHERE a.ApprovalID = @ApprovalID
                  AND a.CRID = @CRID
                  AND a.AssignedTo = @AssignedTo
                  AND ws.StepOrder = @StepOrder
                  AND ws.WorkflowID = @WorkflowID
                  AND ws.Active = 1
                  AND a.Active = 1
                  AND a.IsApproved IS NULL
                  AND
                  (
                      @StepOrder <> @TestingStepOrder
                      OR EXISTS
                      (
                          SELECT 1
                          FROM CRManagementDB.dbo.Approval devApproval
                          INNER JOIN CRManagementDB.dbo.WorkflowStep devStep
                              ON devStep.StepID = devApproval.StepID
                          WHERE devApproval.CRID = a.CRID
                            AND devStep.StepOrder = @DeveloperImplementationStepOrder
                            AND devStep.WorkflowID = @WorkflowID
                            AND devStep.Active = 1
                            AND devApproval.Active = 1
                            AND devApproval.IsApproved = 1
                            AND devApproval.ApprovalID =
                            (
                                SELECT TOP 1 latest.ApprovalID
                                FROM CRManagementDB.dbo.Approval latest
                                INNER JOIN CRManagementDB.dbo.WorkflowStep latestStep
                                    ON latestStep.StepID = latest.StepID
                                WHERE latest.CRID = a.CRID
                                  AND latestStep.StepOrder = @DeveloperImplementationStepOrder
                                  AND latestStep.WorkflowID = @WorkflowID
                                  AND latestStep.Active = 1
                                  AND latest.Active = 1
                                ORDER BY latest.AssignedDate DESC, latest.ApprovalID DESC
                            )
                      )
                  )";

            var parameters = new DynamicParameters();
            parameters.Add("@ApprovalID", approvalId);
            parameters.Add("@CRID", crId);
            parameters.Add("@AssignedTo", assignedTo);
            parameters.Add("@StepOrder", stepOrder);
            parameters.Add("@WorkflowID", WorkflowID);
            parameters.Add("@TestingStepOrder", TestingStepOrder);
            parameters.Add("@DeveloperImplementationStepOrder", DeveloperImplementationStepOrder);

            var result = _connectionService.ReturnWithPara(query, parameters);
            return result.Rows.Count > 0 && Convert.ToInt32(result.Rows[0][0]) > 0;
        }

        private bool IsLatestDeveloperImplementationApproved(int crId)
        {
            var query = @"
                SELECT TOP 1 a.IsApproved
                FROM CRManagementDB.dbo.Approval a
                INNER JOIN CRManagementDB.dbo.WorkflowStep ws
                    ON ws.StepID = a.StepID
                WHERE a.CRID = @CRID
                  AND ws.StepOrder = @StepOrder
                  AND ws.WorkflowID = @WorkflowID
                  AND ws.Active = 1
                  AND a.Active = 1
                ORDER BY a.AssignedDate DESC, a.ApprovalID DESC";

            var parameters = new DynamicParameters();
            parameters.Add("@CRID", crId);
            parameters.Add("@StepOrder", DeveloperImplementationStepOrder);
            parameters.Add("@WorkflowID", WorkflowID);

            var result = _connectionService.ReturnWithPara(query, parameters);
            return result.Rows.Count > 0 &&
                   result.Rows[0][0] != DBNull.Value &&
                   Convert.ToInt32(result.Rows[0][0]) == 1;
        }

        // ---------------------------------------------------------
        // 12. COMMON ASSIGNED NOTIFICATION METHOD
        // ---------------------------------------------------------

        private async Task NotifyStepAssignedAsync(
            int crId,
            int approvalId,
            int assignedToUserId,
            int stepOrder,
            string templateName,
            string subject,
            string logTag)
        {
            try
            {
                if (crId <= 0 || approvalId <= 0 || assignedToUserId <= 0)
                {
                    Console.WriteLine(
                        $"[{logTag}] Invalid notification arguments.");
                    return;
                }

                var approvalQuery = @"
                    SELECT a.StepID
                    FROM CRManagementDB.dbo.Approval a
                    INNER JOIN CRManagementDB.dbo.WorkflowStep ws
                        ON ws.StepID = a.StepID
                    WHERE a.ApprovalID = @ApprovalID
                      AND a.CRID = @CRID
                      AND a.AssignedTo = @AssignedTo
                      AND ws.StepOrder = @StepOrder
                      AND ws.WorkflowID = @WorkflowID
                      AND ws.Active = 1
                      AND a.Active = 1
                      AND a.IsApproved IS NULL";

                var approvalParameters = new DynamicParameters();
                approvalParameters.Add("@ApprovalID", approvalId);
                approvalParameters.Add("@CRID", crId);
                approvalParameters.Add("@AssignedTo", assignedToUserId);
                approvalParameters.Add("@StepOrder", stepOrder);
                approvalParameters.Add("@WorkflowID", WorkflowID);

                var approvalTable = _connectionService.ReturnWithPara(
                    approvalQuery, approvalParameters);

                if (approvalTable.Rows.Count == 0 ||
                    approvalTable.Rows[0]["StepID"] == DBNull.Value)
                {
                    Console.WriteLine(
                        $"[{logTag}] Approval not found, inactive, or already processed. " +
                        $"ApprovalID={approvalId}");
                    return;
                }

                var stepId = Convert.ToInt32(approvalTable.Rows[0]["StepID"]);

                if (stepOrder == TestingStepOrder && !IsLatestDeveloperImplementationApproved(crId))
                {
                    Console.WriteLine(
                        $"[{logTag}] Step 3 notification skipped because the latest Step 7 approval is not approved. CRID={crId}");
                    return;
                }

                if (stepId <= 0)
                {
                    Console.WriteLine(
                        $"[{logTag}] StepID not found for StepOrder={stepOrder}.");
                    return;
                }

                var assignedToUserName = assignedToUserId.ToString();

                var cr = GetChangeRequests(
                    new List<int> { crId }).Values.FirstOrDefault();

                if (cr == null)
                {
                    Console.WriteLine(
                        $"[{logTag}] Change Request not found: {crId}");
                    return;
                }

                var userNames = new List<string>
                {
                    assignedToUserName
                };

                if (!string.IsNullOrWhiteSpace(cr.UserName))
                    userNames.Add(cr.UserName);

                var userLookup = GetUsers(
                    userNames.Distinct(
                        StringComparer.OrdinalIgnoreCase).ToList());

                if (!userLookup.TryGetValue(
                        assignedToUserName, out var assigneeUser) ||
                    string.IsNullOrWhiteSpace(assigneeUser.Email))
                {
                    Console.WriteLine(
                        $"[{logTag}] Assignee email not found: {assignedToUserName}");
                    return;
                }

                // All assigned notifications use the same notification type.
                // The actual workflow StepID differentiates the notification.
                if (IsNotificationAlreadySent(
                        crId,
                        assignedToUserId,
                        stepId,
                        "ApprovalNotification"))
                {
                    Console.WriteLine(
                        $"[{logTag}] Notification already exists. " +
                        $"CRID={crId}, ApprovalID={approvalId}");
                    return;
                }

                PopulateChangeRequest(
                    cr,
                    userLookup,
                    GetPriorities(),
                    GetModules(),
                    GetDivisions());

                cr.ApproverUserName = GetRecipientName(
                    assignedToUserId, userLookup);

                if (!IsApprovalStillPending(
                        approvalId, crId, assignedToUserId, stepOrder))
                {
                    Console.WriteLine(
                        $"[{logTag}] Approval is no longer pending; email skipped. ApprovalID={approvalId}");
                    return;
                }

                var request = new EmailRequest
                {
                    To = assigneeUser.Email,
                    Subject = subject,
                    TemplateName = templateName,
                    Model = crId,
                    CrModel = cr
                };

                await _emailService.SendAsync(request);

                InsertEmailNotification(
                    crId,
                    assignedToUserId,
                    stepId,
                    assigneeUser.Email,
                    "ApprovalNotification");

                Console.WriteLine(
                    $"[{logTag}] Email sent successfully. " +
                    $"CRID={crId}, ApprovalID={approvalId}");
            }
            catch (Exception ex)
            {
                Console.WriteLine(
                    $"[{logTag}] Failed. CRID={crId}, ApprovalID={approvalId}: {ex}");
            }
        }

        // ---------------------------------------------------------
        // 13. CHANGE REQUEST DISPLAY PROPERTIES
        // ---------------------------------------------------------

        private void PopulateChangeRequest(
            ChangeRequest cr,
            Dictionary<string, UserInfo> userLookup,
            Dictionary<int, string> priorityLookup,
            Dictionary<int, string> moduleLookup,
            Dictionary<int, string> divisionLookup)
        {
            cr.Division = divisionLookup.TryGetValue(
                cr.DivisionID, out var divisionName)
                ? divisionName
                : "-";

            cr.Module = moduleLookup.TryGetValue(
                cr.ModuleID, out var moduleName)
                ? moduleName
                : "-";

            cr.Priority = priorityLookup.TryGetValue(
                cr.PriorityID, out var priorityName)
                ? priorityName
                : "-";

            // AssignedBy side: the original requester's display name.
            // Bind in templates as @Model.RequestedBy
            if (!string.IsNullOrWhiteSpace(cr.UserName) &&
                userLookup.TryGetValue(cr.UserName, out var requester))
            {
                cr.RequestedBy = string.IsNullOrWhiteSpace(requester.FullName)
                    ? cr.UserName
                    : $"{cr.UserName} - {requester.FullName}";
            }
            else
            {
                cr.RequestedBy = cr.UserName ?? "-";
            }

            // AssignedTo side (per workflow step): fills every per-step
            // name property already on ChangeRequest so any template can
            // bind directly to @Model.AssessmentUserName,
            // @Model.SecurityUserName, @Model.TesterUserName, etc.
            PopulateApprovalChainNames(cr);
        }

        // ---------------------------------------------------------
        // 13b. APPROVAL CHAIN NAME BINDING (AssignedTo per step)
        // ---------------------------------------------------------

        private void PopulateApprovalChainNames(ChangeRequest cr)
        {
            if (cr == null || cr.CRID <= 0)
                return;

            var query = @"
                SELECT
                    ws.StepOrder,
                    a.AssignedTo,
                    a.AssignedDate,
                    a.ApprovalID
                FROM CRManagementDB.dbo.Approval a
                INNER JOIN CRManagementDB.dbo.WorkflowStep ws
                    ON ws.StepID = a.StepID
                WHERE a.CRID = @CRID
                  AND a.Active = 1
                  AND ws.Active = 1
                  AND ws.WorkflowID = @WorkflowID
                  AND a.AssignedTo IS NOT NULL
                  AND a.AssignedTo > 0";

            var parameters = new DynamicParameters();
            parameters.Add("@CRID", cr.CRID);
            parameters.Add("@WorkflowID", WorkflowID);

            var table = _connectionService.ReturnWithPara(query, parameters);

            if (table.Rows.Count == 0)
                return;

            var rows = table.AsEnumerable()
                .Select(r => new
                {
                    StepOrder = Convert.ToInt32(r["StepOrder"]),
                    AssignedTo = Convert.ToInt32(r["AssignedTo"]),
                    AssignedDate = r["AssignedDate"] == DBNull.Value
                        ? (DateTime?)null
                        : Convert.ToDateTime(r["AssignedDate"]),
                    ApprovalID = Convert.ToInt32(r["ApprovalID"])
                })
                .ToList();

            // Latest AssignedTo per StepOrder.
            var latestByStep = rows
                .GroupBy(r => r.StepOrder)
                .ToDictionary(
                    g => g.Key,
                    g => g.OrderByDescending(x => x.AssignedDate ?? DateTime.MinValue)
                          .ThenByDescending(x => x.ApprovalID)
                          .First()
                          .AssignedTo);

            var empNos = latestByStep.Values
                .Select(x => x.ToString())
                .Distinct()
                .ToList();

            var userLookup = GetUsers(empNos);

            string NameFor(int stepOrder) =>
                latestByStep.TryGetValue(stepOrder, out var empNo)
                    ? GetRecipientName(empNo, userLookup)
                    : null;

            cr.ApproverUserName = NameFor(DivisionHeadStepOrder) ?? cr.ApproverUserName;
            cr.AssessmentUserName = NameFor(DeveloperDocumentationStepOrder);
            cr.TestingUserName = NameFor(TestingStepOrder);
            cr.TesterUserName = cr.TestingUserName;
            cr.SecurityUserName = NameFor(SecurityStepOrder);
            cr.ISOfficerUserName = cr.SecurityUserName;
            cr.ImplementerUserName = NameFor(DeveloperImplementationStepOrder);
            cr.TestingApproverUserName = NameFor(DivisionHeadTestingStepOrder);
            cr.FinalApproverUserName = NameFor(FinalApprovalStepOrder);
        }

        // ---------------------------------------------------------
        // 14. WORKFLOW STEP HELPER
        // ---------------------------------------------------------

        private int GetStepIdByOrder(int stepOrder)
        {
            var query = @"
                SELECT TOP 1 StepID
                FROM CRManagementDB.dbo.WorkflowStep
                WHERE StepOrder = @StepOrder
                  AND WorkflowID = @WorkflowID
                  AND Active = 1";

            var parameters = new DynamicParameters();
            parameters.Add("@StepOrder", stepOrder);
            parameters.Add("@WorkflowID", WorkflowID);

            var table = _connectionService.ReturnWithPara(query, parameters);

            if (table.Rows.Count == 0)
                return 0;

            return Convert.ToInt32(table.Rows[0]["StepID"]);
        }

        // ---------------------------------------------------------
        // 15. CHECK EXISTING NOTIFICATIONS
        // ---------------------------------------------------------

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

            var table = _connectionService.ReturnWithPara(query, parameters);

            return table.Rows.Count > 0 &&
                   Convert.ToInt32(table.Rows[0][0]) > 0;
        }

        private HashSet<(int CRID, int StepOrder, int AssignedTo)>
            GetAlreadyNotified(List<int> crIds)
        {
            var result =
                new HashSet<(int CRID, int StepOrder, int AssignedTo)>();

            if (crIds == null || !crIds.Any())
                return result;

            var query = @"
                SELECT
                    e.CRID,
                    ws.StepOrder,
                    e.EmpNo
                FROM CRManagementDB.dbo.EmailNotification e
                INNER JOIN CRManagementDB.dbo.WorkflowStep ws
                    ON ws.StepID = e.StepID
                WHERE e.CRID IN @CRIds
                  AND e.Active = 1
                  AND ws.Active = 1
                  AND ws.WorkflowID = @WorkflowID
                  AND
                  (
                      e.NotificationType = 'ApprovalNotification'
                      OR e.NotificationType IS NULL
                  )";

            var parameters = new DynamicParameters();
            parameters.Add("@CRIds", crIds);
            parameters.Add("@WorkflowID", WorkflowID);

            var table = _connectionService.ReturnWithPara(query, parameters);

            foreach (DataRow row in table.Rows)
            {
                result.Add((
                    Convert.ToInt32(row["CRID"]),
                    Convert.ToInt32(row["StepOrder"]),
                    Convert.ToInt32(row["EmpNo"])
                ));
            }

            return result;
        }

        // ---------------------------------------------------------
        // 16. INSERT EMAIL NOTIFICATION
        // ---------------------------------------------------------

        private void InsertEmailNotification(
            int crId,
            int empNo,
            int stepId,
            string emailTo,
            string notificationType = "ApprovalNotification")
        {
            var query = @"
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

            _connectionService.ExecuteWithPara(query, parameters);
        }

        // ---------------------------------------------------------
        // 17. GET USERS
        // ---------------------------------------------------------

        private Dictionary<string, UserInfo> GetUsers(
            List<string> userNames)
        {
            var result = new Dictionary<string, UserInfo>(
                StringComparer.OrdinalIgnoreCase);

            if (userNames == null || !userNames.Any())
                return result;

            var query = @"
                SELECT
                    UserName,
                    FirstName,
                    LastName,
                    Email
                FROM UserManagementRevamp.dbo.Users
                WHERE UserName IN @UserNames
                  AND IsActive = 1";

            var parameters = new DynamicParameters();
            parameters.Add("@UserNames", userNames);

            var table = _connectionService.ReturnWithPara2(
                query, parameters);

            foreach (DataRow row in table.Rows)
            {
                var userName = row["UserName"]?.ToString();

                if (string.IsNullOrWhiteSpace(userName) ||
                    result.ContainsKey(userName))
                {
                    continue;
                }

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

        // ---------------------------------------------------------
        // 18. GET CHANGE REQUESTS
        // ---------------------------------------------------------

        private Dictionary<int, ChangeRequest> GetChangeRequests(
            List<int> crIds)
        {
            var result = new Dictionary<int, ChangeRequest>();

            if (crIds == null || !crIds.Any())
                return result;

            var query = @"
                SELECT
                    CRID,
                    CRNumber,
                    ChangeTitle,
                    DivisionID,
                    ModuleID,
                    PriorityID,
                    RequestedDate,
                    RequesterUserName AS UserName
                FROM CRManagementDB.dbo.ChangeRequest
                WHERE CRID IN @CRIds
                  AND Active = 1";

            var parameters = new DynamicParameters();
            parameters.Add("@CRIds", crIds);

            var rows = _connectionService.Query<ChangeRequest>(
                query, parameters);

            foreach (var cr in rows)
            {
                if (!result.ContainsKey(cr.CRID))
                    result.Add(cr.CRID, cr);
            }

            return result;
        }

        // ---------------------------------------------------------
        // 19. REFERENCE DATA
        // ---------------------------------------------------------

        private Dictionary<int, string> GetPriorities()
        {
            var result = new Dictionary<int, string>();

            var query = @"
                SELECT PriorityID, PriorityName
                FROM CRManagementDB.dbo.Priority
                WHERE Active = 1";

            var table = _connectionService.ReturnWithPara(
                query, new DynamicParameters());

            foreach (DataRow row in table.Rows)
            {
                var id = Convert.ToInt32(row["PriorityID"]);

                if (!result.ContainsKey(id))
                    result.Add(id, row["PriorityName"]?.ToString());
            }

            return result;
        }

        private Dictionary<int, string> GetModules()
        {
            var result = new Dictionary<int, string>();

            var query = @"
                SELECT ModuleID, ModuleName
                FROM CRManagementDB.dbo.Module
                WHERE Active = 1";

            var table = _connectionService.ReturnWithPara(
                query, new DynamicParameters());

            foreach (DataRow row in table.Rows)
            {
                var id = Convert.ToInt32(row["ModuleID"]);

                if (!result.ContainsKey(id))
                    result.Add(id, row["ModuleName"]?.ToString());
            }

            return result;
        }

        private Dictionary<int, string> GetDivisions()
        {
            var result = new Dictionary<int, string>();

            var query = @"
                SELECT DivisionID, DivisionName
                FROM CRManagementDB.dbo.Division
                WHERE Active = 1";

            var table = _connectionService.ReturnWithPara(
                query, new DynamicParameters());

            foreach (DataRow row in table.Rows)
            {
                var id = Convert.ToInt32(row["DivisionID"]);

                if (!result.ContainsKey(id))
                    result.Add(id, row["DivisionName"]?.ToString());
            }

            return result;
        }

        // ---------------------------------------------------------
        // 20. RECIPIENT NAME
        // ---------------------------------------------------------

        private string GetRecipientName(
            int empNo,
            Dictionary<string, UserInfo> userLookup)
        {
            var lookupKey = empNo.ToString();

            if (userLookup != null &&
                userLookup.TryGetValue(lookupKey, out var user))
            {
                if (!string.IsNullOrWhiteSpace(user.FullName))
                    return $"{user.FullName}";   // e.g. "John Doe - 12345"

                return $"{user.UserName}";        // fallback if no FullName
            }

            return empNo.ToString();   // fallback if user record not found at all
        }
    }
}