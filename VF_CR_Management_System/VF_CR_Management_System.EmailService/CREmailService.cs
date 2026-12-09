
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
            public int AssignedBy { get; set; }
            public int AssignedTo { get; set; }
            public DateTime? ApprovalDate { get; set; }
        }

        private class TestingFailedRow
        {
            public int ApprovalID { get; set; }
            public int CRID { get; set; }
            public int TestingStepID { get; set; }

            public int? TesterAssignedTo { get; set; }

            public int? DeveloperDocumentationAssignedTo { get; set; }

            public int? DeveloperImplementationAssignedTo { get; set; }

            public string Comments { get; set; }

            public DateTime? ApprovalDate { get; set; }
        }

        private class SecurityRejectionRow
        {
            public int ApprovalID { get; set; }
            public int CRID { get; set; }
            public int SecurityStepID { get; set; }
            public int SecurityAssignedTo { get; set; }
            public int DeveloperAssignedTo { get; set; }
            public string Comments { get; set; }
            public DateTime? ApprovalDate { get; set; }
        }

        private class FinalApprovalRow
        {
            public int ApprovalID { get; set; }

            public int CRID { get; set; }

            public int DivisionHeadTestingStepID { get; set; }

            public int FinalApproverAssignedTo { get; set; }

            public DateTime? ApprovalDate { get; set; }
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

        // Pending approval templates.
        // StepOrder 3 remains TesterAssignment because this is
        // the notification sent when a tester is assigned.
        private static readonly Dictionary<int, string> StepTemplateMap =
            new Dictionary<int, string>
            {
                { 1, "DivisionHeadApproval" },
                { 2, "DeveloperDocumentation" },
                //{ 3, "TesterAssignment" },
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
        // 1. SEND PENDING APPROVAL REMINDERS
        // ---------------------------------------------------------

        public async Task SendReminder1()
        {
            try
            {
                Console.WriteLine("[Reminder] Starting reminder process.");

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
                    WHERE a.IsApproved IS NULL
                      AND a.Active = 1
                      AND ws.Active = 1
                      AND ws.WorkflowID = @WorkflowID
                      AND a.AssignedTo IS NOT NULL";

                var parameters = new DynamicParameters();
                parameters.Add("@WorkflowID", WorkflowID);

                var table = _connectionService.ReturnWithPara(query, parameters);

                var pendingApprovals = table.AsEnumerable()
                    .Select(row => new PendingApprovalRow
                    {
                        ApprovalID = Convert.ToInt32(row["ApprovalID"]),
                        CRID = Convert.ToInt32(row["CRID"]),
                        StepID = Convert.ToInt32(row["StepID"]),
                        StepOrder = Convert.ToInt32(row["StepOrder"]),
                        AssignedBy = row["AssignedBy"] == DBNull.Value
                            ? 0
                            : Convert.ToInt32(row["AssignedBy"]),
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
                    $"[Reminder] Pending approvals found: {pendingApprovals.Count}");

                if (!pendingApprovals.Any())
                    return;

                var pendingTesterApprovals = pendingApprovals
                    .Where(x => x.StepOrder == TestingStepOrder)
                    .ToList();

                Console.WriteLine(
                    $"[TesterAssignment] Pending StepOrder 3 approvals: {pendingTesterApprovals.Count}");

                foreach (var tester in pendingTesterApprovals)
                {
                    Console.WriteLine(
                        $"[TesterAssignment] ApprovalID={tester.ApprovalID}, " +
                        $"CRID={tester.CRID}, StepID={tester.StepID}, " +
                        $"AssignedTo={tester.AssignedTo}");
                }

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
                            cr,
                            userLookup,
                            priorityLookup,
                            moduleLookup,
                            divisionLookup);

                        var templateName = StepTemplateMap[approval.StepOrder];
                        var subject = GetApprovalEmailSubject(approval.StepOrder);

                        var request = new EmailRequest
                        {
                            To = assigneeUser.Email,
                            Subject = subject,
                            TemplateName = templateName,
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
                            $"StepOrder={approval.StepOrder}, " +
                            $"Template={templateName}, To={assigneeUser.Email}");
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
                    return "CR Management System | Pending Division Head Approval";

                case DeveloperDocumentationStepOrder:
                    return "CR Management System | Developer Documentation Assigned";

                case TestingStepOrder:
                    return "CR Management System | Testing Assigned";

                case DivisionHeadDocumentationStepOrder:
                    return "CR Management System | Pending Division Head Documentation Approval";

                case SecurityStepOrder:
                    return "CR Management System | IS Security Approval Required";

                case DivisionHeadSecurityStepOrder:
                    return "CR Management System | Pending Division Head Security Approval";

                case DeveloperImplementationStepOrder:
                    return "CR Management System | Development Approved - Implementation Required";

                default:
                    return "CR Management System | Pending Action Reminder";
            }
        }

        // ---------------------------------------------------------
        // 2. TESTING PASSED NOTIFICATION
        //
        // Condition:
        // WorkflowStep.StepOrder = 3
        // Approval.IsApproved = 1
        //
        // Recipient:
        // Approval.AssignedBy
        //
        // Template:
        // TestingPassed.cshtml
        // ---------------------------------------------------------

        public async Task SendTestingPassedNotification()
        {
            try
            {
                Console.WriteLine(
                    "[TestingPassed] Starting notification process.");

                var query = @"
                    SELECT
                        a.ApprovalID,
                        a.CRID,
                        a.StepID,
                        a.AssignedBy,
                        a.AssignedTo,
                        a.ApprovalDate
                    FROM CRManagementDB.dbo.Approval a
                    INNER JOIN CRManagementDB.dbo.WorkflowStep ws
                        ON ws.StepID = a.StepID
                    WHERE ws.StepOrder = @TestingStepOrder
                      AND ws.WorkflowID = @WorkflowID
                      AND ws.Active = 1
                      AND a.IsApproved = 1
                      AND a.Active = 1
                      AND a.AssignedBy IS NOT NULL";

                var parameters = new DynamicParameters();
                parameters.Add("@TestingStepOrder", TestingStepOrder);
                parameters.Add("@WorkflowID", WorkflowID);

                var table = _connectionService.ReturnWithPara(
                    query, parameters);

                var approvedTestingRows = table.AsEnumerable()
                    .Select(row => new TestingPassedRow
                    {
                        ApprovalID = Convert.ToInt32(row["ApprovalID"]),
                        CRID = Convert.ToInt32(row["CRID"]),
                        StepID = Convert.ToInt32(row["StepID"]),
                        AssignedBy = Convert.ToInt32(row["AssignedBy"]),
                        AssignedTo = row["AssignedTo"] == DBNull.Value
                            ? 0
                            : Convert.ToInt32(row["AssignedTo"]),
                        ApprovalDate = row["ApprovalDate"] == DBNull.Value
                            ? (DateTime?)null
                            : Convert.ToDateTime(row["ApprovalDate"])
                    })
                    .ToList();

                Console.WriteLine(
                    $"[TestingPassed] Approved testing records found: {approvedTestingRows.Count}");

                if (!approvedTestingRows.Any())
                {
                    Console.WriteLine(
                        "[TestingPassed] No approved testing records found.");
                    return;
                }

                var crIds = approvedTestingRows
                    .Select(x => x.CRID)
                    .Distinct()
                    .ToList();

                var crLookup = GetChangeRequests(crIds);

                var allUserNames = approvedTestingRows
                    .Select(x => x.AssignedBy.ToString())
                    .Union(
                        approvedTestingRows
                            .Where(x => x.AssignedTo > 0)
                            .Select(x => x.AssignedTo.ToString()),
                        StringComparer.OrdinalIgnoreCase)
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

                foreach (var approval in approvedTestingRows)
                {
                    try
                    {
                        var assignedByUserName = approval.AssignedBy.ToString();

                        Console.WriteLine(
                            $"[TestingPassed] Processing CRID={approval.CRID}, " +
                            $"ApprovalID={approval.ApprovalID}, " +
                            $"AssignedBy={assignedByUserName}");

                        if (!crLookup.TryGetValue(approval.CRID, out var cr))
                        {
                            Console.WriteLine(
                                $"[TestingPassed] CR not found: {approval.CRID}");
                            continue;
                        }

                        if (!userLookup.TryGetValue(
                                assignedByUserName, out var assignedByUser) ||
                            string.IsNullOrWhiteSpace(assignedByUser.Email))
                        {
                            Console.WriteLine(
                                $"[TestingPassed] AssignedBy user/email not found: " +
                                assignedByUserName);
                            continue;
                        }

                        // Prevent duplicate TestingPassed notifications.
                        if (IsNotificationAlreadySent(
                                approval.CRID,
                                approval.AssignedBy,
                                approval.StepID,
                                "TestingPassed"))
                        {
                            Console.WriteLine(
                                $"[TestingPassed] Already notified. " +
                                $"CRID={approval.CRID}, " +
                                $"AssignedBy={approval.AssignedBy}");
                            continue;
                        }

                        PopulateChangeRequest(
                            cr,
                            userLookup,
                            priorityLookup,
                            moduleLookup,
                            divisionLookup);

                        // The email is sent to AssignedBy.
                        // Set this property for the greeting in the template.
                        cr.ApproverUserName =
                            $"{assignedByUser.UserName} - {assignedByUser.FullName}";

                        var request = new EmailRequest
                        {
                            To = assignedByUser.Email,
                            Subject = "CR Management System | QA Testing Successfully Passed",
                            TemplateName = TestingPassedTemplate,
                            Model = approval.CRID,
                            CrModel = cr
                        };

                        Console.WriteLine(
                            $"[TestingPassed] Sending email to {assignedByUser.Email}");

                        await _emailService.SendAsync(request);

                        // Record notification only after successful email sending.
                        InsertEmailNotification(
                            approval.CRID,
                            approval.AssignedBy,
                            approval.StepID,
                            assignedByUser.Email,
                            "TestingPassed");

                        Console.WriteLine(
                            $"[TestingPassed] Email sent successfully. " +
                            $"CRID={approval.CRID}, " +
                            $"ApprovalID={approval.ApprovalID}, " +
                            $"Recipient={assignedByUser.Email}");
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine(
                            $"[TestingPassed] Error for ApprovalID={approval.ApprovalID}: {ex}");
                    }
                }

                Console.WriteLine(
                    "[TestingPassed] Notification process completed.");
            }
            catch (Exception ex)
            {
                Console.WriteLine(
                    $"[TestingPassed] General error: {ex}");
            }
        }

        // ---------------------------------------------------------
        // 3. DIVISION HEAD REJECTION NOTIFICATION
        // ---------------------------------------------------------

        public async Task SendRejectionNotification1()
        {
            await SendRequesterRejectionNotificationAsync(
                DivisionHeadStepOrder,
                DivisionHeadRejectionTemplate,
                "CR Management System | Division Head Rejection",
                "DivisionHeadRejection");
        }

        private async Task SendRequesterRejectionNotificationAsync(
            int stepOrder,
            string templateName,
            string subject,
            string notificationType)
        {
            try
            {
                Console.WriteLine(
                    $"[{notificationType}] Starting rejection notification.");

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
                    WHERE ws.StepOrder = @StepOrder
                      AND ws.WorkflowID = @WorkflowID
                      AND ws.Active = 1
                      AND a.IsApproved = 0
                      AND a.Active = 1";

                var parameters = new DynamicParameters();
                parameters.Add("@StepOrder", stepOrder);
                parameters.Add("@WorkflowID", WorkflowID);

                var table = _connectionService.ReturnWithPara(
                    query, parameters);

                var rejectedApprovals = table.AsEnumerable()
                    .Select(row => new PendingApprovalRow
                    {
                        ApprovalID = Convert.ToInt32(row["ApprovalID"]),
                        CRID = Convert.ToInt32(row["CRID"]),
                        StepID = Convert.ToInt32(row["StepID"]),
                        StepOrder = Convert.ToInt32(row["StepOrder"]),
                        AssignedTo = row["AssignedTo"] == DBNull.Value
                            ? 0
                            : Convert.ToInt32(row["AssignedTo"])
                    })
                    .ToList();

                if (!rejectedApprovals.Any())
                {
                    Console.WriteLine(
                        $"[{notificationType}] No rejected approvals found.");
                    return;
                }

                var crLookup = GetChangeRequests(
                    rejectedApprovals.Select(x => x.CRID).Distinct().ToList());

                var userNames = crLookup.Values
                    .Select(x => x.UserName)
                    .Where(x => !string.IsNullOrWhiteSpace(x))
                    .Union(
                        rejectedApprovals
                            .Where(x => x.AssignedTo > 0)
                            .Select(x => x.AssignedTo.ToString()),
                        StringComparer.OrdinalIgnoreCase)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                var userLookup = GetUsers(userNames);

                var priorityLookup = GetPriorities();
                var moduleLookup = GetModules();
                var divisionLookup = GetDivisions();

                foreach (var approval in rejectedApprovals)
                {
                    try
                    {
                        if (!crLookup.TryGetValue(approval.CRID, out var cr))
                            continue;

                        var requesterUserName = cr.UserName;

                        if (string.IsNullOrWhiteSpace(requesterUserName) ||
                            !int.TryParse(requesterUserName, out var requesterEmpNo))
                        {
                            Console.WriteLine(
                                $"[{notificationType}] Invalid requester. CRID={approval.CRID}");
                            continue;
                        }

                        if (!userLookup.TryGetValue(
                                requesterUserName, out var requesterUser) ||
                            string.IsNullOrWhiteSpace(requesterUser.Email))
                        {
                            Console.WriteLine(
                                $"[{notificationType}] Requester email not found: {requesterUserName}");
                            continue;
                        }

                        if (IsNotificationAlreadySent(
                                approval.CRID,
                                requesterEmpNo,
                                approval.StepID,
                                notificationType))
                        {
                            Console.WriteLine(
                                $"[{notificationType}] Already notified. CRID={approval.CRID}");
                            continue;
                        }

                        PopulateChangeRequest(
                            cr,
                            userLookup,
                            priorityLookup,
                            moduleLookup,
                            divisionLookup);

                        var rejecterUserName = approval.AssignedTo.ToString();

                        cr.ApproverUserName =
                            userLookup.TryGetValue(
                                rejecterUserName, out var rejecterUser)
                                ? $"{rejecterUserName} - {rejecterUser.FullName}"
                                : rejecterUserName;

                        var request = new EmailRequest
                        {
                            To = requesterUser.Email,
                            Subject = subject,
                            TemplateName = templateName,
                            Model = approval.CRID,
                            CrModel = cr
                        };

                        await _emailService.SendAsync(request);

                        InsertEmailNotification(
                            approval.CRID,
                            requesterEmpNo,
                            approval.StepID,
                            requesterUser.Email,
                            notificationType);

                        Console.WriteLine(
                            $"[{notificationType}] Sent successfully. CRID={approval.CRID}");
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine(
                            $"[{notificationType}] Error for ApprovalID={approval.ApprovalID}: {ex}");
                    }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine(
                    $"[{notificationType}] General error: {ex}");
            }
        }

        // ---------------------------------------------------------
        // 4. IS SECURITY REJECTION
        // Recipient: Developer Documentation assignee (StepOrder 2).
        // ---------------------------------------------------------

        public async Task SendISSecurityRejectionNotification()
        {
            try
            {
                Console.WriteLine(
                    "[SecurityRejection] Starting notification process.");

                var query = @"
                    SELECT
                        securityApproval.ApprovalID,
                        securityApproval.CRID,
                        securityApproval.StepID AS SecurityStepID,
                        securityApproval.AssignedTo AS SecurityAssignedTo,
                        securityApproval.Comments,
                        securityApproval.ApprovalDate,
                        developerApproval.AssignedTo AS DeveloperAssignedTo
                    FROM CRManagementDB.dbo.Approval securityApproval
                    INNER JOIN CRManagementDB.dbo.WorkflowStep securityStep
                        ON securityStep.StepID = securityApproval.StepID
                    OUTER APPLY
                    (
                        SELECT TOP 1
                            devApproval.AssignedTo,
                            devApproval.AssignedDate,
                            devApproval.ApprovalID
                        FROM CRManagementDB.dbo.Approval devApproval
                        INNER JOIN CRManagementDB.dbo.WorkflowStep devStep
                            ON devStep.StepID = devApproval.StepID
                        WHERE devApproval.CRID = securityApproval.CRID
                          AND devStep.StepOrder = @DeveloperDocumentationStepOrder
                          AND devStep.WorkflowID = @WorkflowID
                          AND devStep.Active = 1
                          AND devApproval.Active = 1
                          AND devApproval.AssignedTo IS NOT NULL
                        ORDER BY
                            devApproval.AssignedDate DESC,
                            devApproval.ApprovalID DESC
                    ) developerApproval
                    WHERE securityStep.StepOrder = @SecurityStepOrder
                      AND securityStep.WorkflowID = @WorkflowID
                      AND securityStep.Active = 1
                      AND securityApproval.IsApproved = 0
                      AND securityApproval.Active = 1
                      AND developerApproval.AssignedTo IS NOT NULL";

                var parameters = new DynamicParameters();
                parameters.Add("@SecurityStepOrder", SecurityStepOrder);
                parameters.Add(
                    "@DeveloperDocumentationStepOrder",
                    DeveloperDocumentationStepOrder);
                parameters.Add("@WorkflowID", WorkflowID);

                var table = _connectionService.ReturnWithPara(
                    query, parameters);

                var rejectedApprovals = table.AsEnumerable()
                    .Select(row => new SecurityRejectionRow
                    {
                        ApprovalID = Convert.ToInt32(row["ApprovalID"]),
                        CRID = Convert.ToInt32(row["CRID"]),
                        SecurityStepID = Convert.ToInt32(row["SecurityStepID"]),
                        SecurityAssignedTo = row["SecurityAssignedTo"] == DBNull.Value
                            ? 0
                            : Convert.ToInt32(row["SecurityAssignedTo"]),
                        DeveloperAssignedTo = Convert.ToInt32(row["DeveloperAssignedTo"]),
                        Comments = row["Comments"] == DBNull.Value
                            ? null
                            : row["Comments"].ToString(),
                        ApprovalDate = row["ApprovalDate"] == DBNull.Value
                            ? (DateTime?)null
                            : Convert.ToDateTime(row["ApprovalDate"])
                    })
                    .ToList();

                Console.WriteLine(
                    $"[SecurityRejection] Found {rejectedApprovals.Count} rejected approvals.");

                if (!rejectedApprovals.Any())
                    return;

                var crLookup = GetChangeRequests(
                    rejectedApprovals.Select(x => x.CRID).Distinct().ToList());

                var allUserNames = rejectedApprovals
                    .Select(x => x.DeveloperAssignedTo.ToString())
                    .Union(
                        rejectedApprovals
                            .Where(x => x.SecurityAssignedTo > 0)
                            .Select(x => x.SecurityAssignedTo.ToString()),
                        StringComparer.OrdinalIgnoreCase)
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

                foreach (var approval in rejectedApprovals)
                {
                    try
                    {
                        if (!crLookup.TryGetValue(approval.CRID, out var cr))
                            continue;

                        var developerUserName =
                            approval.DeveloperAssignedTo.ToString();

                        if (!userLookup.TryGetValue(
                                developerUserName, out var developerUser) ||
                            string.IsNullOrWhiteSpace(developerUser.Email))
                        {
                            Console.WriteLine(
                                $"[SecurityRejection] Developer email not found: {developerUserName}");
                            continue;
                        }

                        if (IsNotificationAlreadySent(
                                approval.CRID,
                                approval.DeveloperAssignedTo,
                                approval.SecurityStepID,
                                "ISSecurityRejected"))
                        {
                            Console.WriteLine(
                                $"[SecurityRejection] Already notified. CRID={approval.CRID}");
                            continue;
                        }

                        PopulateChangeRequest(
                            cr,
                            userLookup,
                            priorityLookup,
                            moduleLookup,
                            divisionLookup);

                        var securityUserName =
                            approval.SecurityAssignedTo.ToString();

                        cr.ApproverUserName =
                            userLookup.TryGetValue(
                                securityUserName, out var securityUser)
                                ? $"{securityUserName} - {securityUser.FullName}"
                                : securityUserName;

                        var emailRequest = new EmailRequest
                        {
                            To = developerUser.Email,
                            Subject = "CR Management System | IS Security Rejection",
                            TemplateName = ISOfficerRejectionTemplate,
                            Model = approval.CRID,
                            CrModel = cr
                        };

                        await _emailService.SendAsync(emailRequest);

                        InsertEmailNotification(
                            approval.CRID,
                            approval.DeveloperAssignedTo,
                            approval.SecurityStepID,
                            developerUser.Email,
                            "ISSecurityRejected");

                        Console.WriteLine(
                            $"[SecurityRejection] Successfully sent. CRID={approval.CRID}");
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine(
                            $"[SecurityRejection] Error for ApprovalID={approval.ApprovalID}: {ex}");
                    }
                }

                Console.WriteLine(
                    "[SecurityRejection] Notification process completed.");
            }
            catch (Exception ex)
            {
                Console.WriteLine(
                    $"[SecurityRejection] General error: {ex}");
            }
        }



        public async Task SendTesterAssignmentNotification()
        {
            try
            {
                Console.WriteLine(
                    "[TesterAssignment] Starting notification process.");

                var query = @"
            SELECT
                developerApproval.ApprovalID,
                developerApproval.CRID,
                developerApproval.StepID AS DeveloperImplementationStepID,
                developerApproval.ApprovalDate,
                testingApproval.StepID AS TestingStepID,
                testingApproval.TesterAssignedTo

            FROM CRManagementDB.dbo.Approval developerApproval

            INNER JOIN CRManagementDB.dbo.WorkflowStep developerStep
                ON developerStep.StepID = developerApproval.StepID

            OUTER APPLY
            (
                SELECT TOP 1
                    testerApproval.StepID,
                    testerApproval.AssignedTo AS TesterAssignedTo,
                    testerApproval.AssignedDate,
                    testerApproval.ApprovalID

                FROM CRManagementDB.dbo.Approval testerApproval

                INNER JOIN CRManagementDB.dbo.WorkflowStep testerStep
                    ON testerStep.StepID = testerApproval.StepID

                WHERE testerApproval.CRID = developerApproval.CRID
                  AND testerStep.StepOrder = @TestingStepOrder
                  AND testerStep.WorkflowID = @WorkflowID
                  AND testerStep.Active = 1
                  AND testerApproval.Active = 1
                  AND testerApproval.AssignedTo IS NOT NULL

                ORDER BY
                    testerApproval.AssignedDate DESC,
                    testerApproval.ApprovalID DESC

            ) testingApproval

            WHERE developerStep.StepOrder = @DeveloperImplementationStepOrder
              AND developerStep.WorkflowID = @WorkflowID
              AND developerStep.Active = 1
              AND developerApproval.IsApproved = 1
              AND developerApproval.Active = 1
              AND testingApproval.TesterAssignedTo IS NOT NULL";

                var parameters = new DynamicParameters();

                parameters.Add(
                    "@DeveloperImplementationStepOrder",
                    DeveloperImplementationStepOrder);

                parameters.Add(
                    "@TestingStepOrder",
                    TestingStepOrder);

                parameters.Add("@WorkflowID", WorkflowID);

                var table = _connectionService.ReturnWithPara(
                    query,
                    parameters);

                var notificationRows = table.AsEnumerable()
                    .Select(row => new TesterAssignmentNotificationRow
                    {
                        ApprovalID = Convert.ToInt32(row["ApprovalID"]),

                        CRID = Convert.ToInt32(row["CRID"]),

                        DeveloperImplementationStepID =
                            Convert.ToInt32(row["DeveloperImplementationStepID"]),

                        TestingStepID =
                            Convert.ToInt32(row["TestingStepID"]),

                        TesterAssignedTo =
                            Convert.ToInt32(row["TesterAssignedTo"]),

                        ApprovalDate = row["ApprovalDate"] == DBNull.Value
                            ? (DateTime?)null
                            : Convert.ToDateTime(row["ApprovalDate"])
                    })
                    .ToList();

                Console.WriteLine(
                    $"[TesterAssignment] Eligible records found: {notificationRows.Count}");

                if (!notificationRows.Any())
                {
                    Console.WriteLine(
                        "[TesterAssignment] No tester notifications required.");

                    return;
                }

                var crIds = notificationRows
                    .Select(x => x.CRID)
                    .Distinct()
                    .ToList();

                var crLookup = GetChangeRequests(crIds);

                var allUserNames = notificationRows
                    .Select(x => x.TesterAssignedTo.ToString())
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

                foreach (var approval in notificationRows)
                {
                    try
                    {
                        Console.WriteLine(
                            $"[TesterAssignment] Processing CRID={approval.CRID}, " +
                            $"ApprovalID={approval.ApprovalID}, " +
                            $"Tester={approval.TesterAssignedTo}");

                        if (!crLookup.TryGetValue(
                                approval.CRID, out var cr))
                        {
                            Console.WriteLine(
                                $"[TesterAssignment] CR not found: {approval.CRID}");

                            continue;
                        }

                        var testerUserName =
                            approval.TesterAssignedTo.ToString();

                        if (!userLookup.TryGetValue(
                                testerUserName, out var testerUser) ||
                            string.IsNullOrWhiteSpace(testerUser.Email))
                        {
                            Console.WriteLine(
                                $"[TesterAssignment] Tester email not found: {testerUserName}");

                            continue;
                        }

                        // Prevent duplicate TesterAssignment emails.
                        if (IsNotificationAlreadySent(
                                approval.CRID,
                                approval.TesterAssignedTo,
                                approval.DeveloperImplementationStepID,
                                "TesterAssignment"))
                        {
                            Console.WriteLine(
                                $"[TesterAssignment] Already notified. " +
                                $"CRID={approval.CRID}, " +
                                $"Tester={approval.TesterAssignedTo}");

                            continue;
                        }

                        PopulateChangeRequest(
                            cr,
                            userLookup,
                            priorityLookup,
                            moduleLookup,
                            divisionLookup);

                        cr.ApproverUserName =
                            $"{testerUser.UserName} - {testerUser.FullName}";

                        var emailRequest = new EmailRequest
                        {
                            To = testerUser.Email,

                            Subject =
                                "CR Management System | Testing Assignment",

                            TemplateName = TesterTemplate,

                            Model = approval.CRID,

                            CrModel = cr
                        };

                        Console.WriteLine(
                            $"[TesterAssignment] Sending email to {testerUser.Email}");

                        await _emailService.SendAsync(emailRequest);

                        // Log only after successful email sending.
                        InsertEmailNotification(
                            approval.CRID,
                            approval.TesterAssignedTo,
                            approval.DeveloperImplementationStepID,
                            testerUser.Email,
                            "TesterAssignment");

                        Console.WriteLine(
                            $"[TesterAssignment] Email sent successfully. " +
                            $"CRID={approval.CRID}, " +
                            $"ApprovalID={approval.ApprovalID}, " +
                            $"Tester={approval.TesterAssignedTo}, " +
                            $"To={testerUser.Email}");
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine(
                            $"[TesterAssignment] Error for CRID={approval.CRID}: {ex}");
                    }
                }

                Console.WriteLine(
                    "[TesterAssignment] Notification process completed.");
            }
            catch (Exception ex)
            {
                Console.WriteLine(
                    $"[TesterAssignment] General error: {ex}");
            }
        }

        // ---------------------------------------------------------
        // QA TESTING FAILED NOTIFICATION
        //
        // Conditions:
        // WorkflowStep.StepOrder = 3
        // Approval.IsApproved = 0
        //
        // Recipient:
        // Developer assigned at Workflow StepOrder 2
        //
        // Template:
        // TestingFailed.cshtml
        // ---------------------------------------------------------


        public async Task SendTestingFailedNotification()
        {
            try
            {
                Console.WriteLine(
                    "[TestingFailed] Starting notification process.");

                // Retrieve failed testing approvals and both developer assignments.
                var query = @"
            SELECT
                testingApproval.ApprovalID,
                testingApproval.CRID,
                testingApproval.StepID AS TestingStepID,
                testingApproval.AssignedTo AS TesterAssignedTo,
                testingApproval.Comments,
                testingApproval.ApprovalDate,

                documentationDeveloper.AssignedTo
                    AS DeveloperDocumentationAssignedTo,

                implementationDeveloper.AssignedTo
                    AS DeveloperImplementationAssignedTo

            FROM CRManagementDB.dbo.Approval testingApproval

            INNER JOIN CRManagementDB.dbo.WorkflowStep testingStep
                ON testingStep.StepID = testingApproval.StepID

            -- Latest active StepOrder 2 developer assignment.
            OUTER APPLY
            (
                SELECT TOP 1
                    devApproval.AssignedTo
                FROM CRManagementDB.dbo.Approval devApproval
                INNER JOIN CRManagementDB.dbo.WorkflowStep devStep
                    ON devStep.StepID = devApproval.StepID
                WHERE devApproval.CRID = testingApproval.CRID
                  AND devStep.StepOrder = @DeveloperDocumentationStepOrder
                  AND devStep.WorkflowID = @WorkflowID
                  AND devStep.Active = 1
                  AND devApproval.Active = 1
                  AND devApproval.AssignedTo IS NOT NULL
                ORDER BY
                    devApproval.AssignedDate DESC,
                    devApproval.ApprovalID DESC
            ) documentationDeveloper

            -- Latest active StepOrder 7 developer assignment.
            OUTER APPLY
            (
                SELECT TOP 1
                    devApproval.AssignedTo
                FROM CRManagementDB.dbo.Approval devApproval
                INNER JOIN CRManagementDB.dbo.WorkflowStep devStep
                    ON devStep.StepID = devApproval.StepID
                WHERE devApproval.CRID = testingApproval.CRID
                  AND devStep.StepOrder = @DeveloperImplementationStepOrder
                  AND devStep.WorkflowID = @WorkflowID
                  AND devStep.Active = 1
                  AND devApproval.Active = 1
                  AND devApproval.AssignedTo IS NOT NULL
                ORDER BY
                    devApproval.AssignedDate DESC,
                    devApproval.ApprovalID DESC
            ) implementationDeveloper

            WHERE testingStep.StepOrder = @TestingStepOrder
              AND testingStep.WorkflowID = @WorkflowID
              AND testingStep.Active = 1
              AND testingApproval.IsApproved = 0
              AND testingApproval.Active = 1

              -- At least one developer must be assigned.
              AND
              (
                    documentationDeveloper.AssignedTo IS NOT NULL
                    OR implementationDeveloper.AssignedTo IS NOT NULL
              )";

                var parameters = new DynamicParameters();

                parameters.Add("@TestingStepOrder", TestingStepOrder);
                parameters.Add(
                    "@DeveloperDocumentationStepOrder",
                    DeveloperDocumentationStepOrder);
                parameters.Add(
                    "@DeveloperImplementationStepOrder",
                    DeveloperImplementationStepOrder);
                parameters.Add("@WorkflowID", WorkflowID);

                var table = _connectionService.ReturnWithPara(
                    query,
                    parameters);

                var failedTestingRows = table.AsEnumerable()
                    .Select(row => new TestingFailedRow
                    {
                        ApprovalID = Convert.ToInt32(row["ApprovalID"]),
                        CRID = Convert.ToInt32(row["CRID"]),
                        TestingStepID = Convert.ToInt32(row["TestingStepID"]),

                        TesterAssignedTo = row["TesterAssignedTo"] == DBNull.Value
                            ? (int?)null
                            : Convert.ToInt32(row["TesterAssignedTo"]),

                        DeveloperDocumentationAssignedTo =
                            row["DeveloperDocumentationAssignedTo"] == DBNull.Value
                                ? (int?)null
                                : Convert.ToInt32(
                                    row["DeveloperDocumentationAssignedTo"]),

                        DeveloperImplementationAssignedTo =
                            row["DeveloperImplementationAssignedTo"] == DBNull.Value
                                ? (int?)null
                                : Convert.ToInt32(
                                    row["DeveloperImplementationAssignedTo"]),

                        Comments = row["Comments"] == DBNull.Value
                            ? null
                            : row["Comments"].ToString(),

                        ApprovalDate = row["ApprovalDate"] == DBNull.Value
                            ? (DateTime?)null
                            : Convert.ToDateTime(row["ApprovalDate"])
                    })
                    .ToList();

                Console.WriteLine(
                    $"[TestingFailed] Failed testing records found: {failedTestingRows.Count}");

                if (!failedTestingRows.Any())
                {
                    Console.WriteLine(
                        "[TestingFailed] No failed testing records found.");
                    return;
                }

                // Get all related Change Requests.
                var crIds = failedTestingRows
                    .Select(x => x.CRID)
                    .Distinct()
                    .ToList();

                var crLookup = GetChangeRequests(crIds);

                // Collect both developer assignments, tester and requester.
                var allUserNames = failedTestingRows
                    .SelectMany(x => new[]
                    {
                x.DeveloperDocumentationAssignedTo,
                x.DeveloperImplementationAssignedTo,
                x.TesterAssignedTo
                    })
                    .Where(x => x.HasValue && x.Value > 0)
                    .Select(x => x.Value.ToString())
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

                foreach (var approval in failedTestingRows)
                {
                    try
                    {
                        Console.WriteLine(
                            $"[TestingFailed] Processing CRID={approval.CRID}, " +
                            $"ApprovalID={approval.ApprovalID}");

                        if (!crLookup.TryGetValue(
                                approval.CRID,
                                out var cr))
                        {
                            Console.WriteLine(
                                $"[TestingFailed] Change Request not found: {approval.CRID}");
                            continue;
                        }

                        // Build a unique recipient list.
                        // If the same employee is assigned to both steps,
                        // only one email will be sent.
                        var developerRecipients = new[]
                        {
                    approval.DeveloperDocumentationAssignedTo,
                    approval.DeveloperImplementationAssignedTo
                }
                        .Where(x => x.HasValue && x.Value > 0)
                        .Select(x => x.Value)
                        .Distinct()
                        .ToList();

                        if (!developerRecipients.Any())
                        {
                            Console.WriteLine(
                                $"[TestingFailed] No developer assignments found for CRID={approval.CRID}");
                            continue;
                        }

                        foreach (var developerEmpNo in developerRecipients)
                        {
                            try
                            {
                                var developerUserName =
                                    developerEmpNo.ToString();

                                // Get developer details.
                                if (!userLookup.TryGetValue(
                                        developerUserName,
                                        out var developerUser) ||
                                    string.IsNullOrWhiteSpace(developerUser.Email))
                                {
                                    Console.WriteLine(
                                        $"[TestingFailed] Developer email not found: {developerUserName}");
                                    continue;
                                }

                                // Check whether this developer has already received
                                // the TestingFailed notification for this CR.
                                if (IsNotificationAlreadySent(
                                        approval.CRID,
                                        developerEmpNo,
                                        approval.TestingStepID,
                                        "TestingFailed"))
                                {
                                    Console.WriteLine(
                                        $"[TestingFailed] Already notified. " +
                                        $"CRID={approval.CRID}, " +
                                        $"Developer={developerEmpNo}");

                                    continue;
                                }

                                // Populate Change Request display properties.
                                PopulateChangeRequest(
                                    cr,
                                    userLookup,
                                    priorityLookup,
                                    moduleLookup,
                                    divisionLookup);

                                cr.ApproverUserName =
                                    $"{developerUser.UserName} - {developerUser.FullName}";

                                // Prepare email.
                                var emailRequest = new EmailRequest
                                {
                                    To = developerUser.Email,

                                    Subject =
                                        "CR Management System | QA Testing Unsuccessful - Developer Corrections Required",

                                    TemplateName = TestingFailedTemplate,

                                    Model = approval.CRID,

                                    CrModel = cr
                                };

                                Console.WriteLine(
                                    $"[TestingFailed] Sending email to " +
                                    $"{developerUser.Email} (Employee No: {developerEmpNo})");

                                // Send email.
                                await _emailService.SendAsync(emailRequest);

                                // Log only after successful sending.
                                InsertEmailNotification(
                                    approval.CRID,
                                    developerEmpNo,
                                    approval.TestingStepID,
                                    developerUser.Email,
                                    "TestingFailed");

                                Console.WriteLine(
                                    $"[TestingFailed] Email sent successfully. " +
                                    $"CRID={approval.CRID}, " +
                                    $"ApprovalID={approval.ApprovalID}, " +
                                    $"Recipient={developerUser.Email}");
                            }
                            catch (Exception ex)
                            {
                                Console.WriteLine(
                                    $"[TestingFailed] Failed for developer " +
                                    $"{developerEmpNo}, CRID={approval.CRID}: {ex}");
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine(
                            $"[TestingFailed] Error for ApprovalID={approval.ApprovalID}: {ex}");
                    }
                }

                Console.WriteLine(
                    "[TestingFailed] Notification process completed.");
            }
            catch (Exception ex)
            {
                Console.WriteLine(
                    $"[TestingFailed] General error: {ex}");
            }
        }



        // ---------------------------------------------------------
        // FINAL APPROVAL NOTIFICATION
        //
        // Condition:
        // StepOrder 8 - Division Head Testing Approval
        // IsApproved = 1
        //
        // Recipient:
        // StepOrder 9 - Final Approval
        // AssignedTo
        //
        // Template:
        // HODFinalApprovalRequired.cshtml
        // ---------------------------------------------------------

        public async Task SendFinalApprovalNotification()
        {
            try
            {
                Console.WriteLine(
                    "[FinalApproval] Starting notification process.");

                var query = @"
            SELECT
                divisionHeadApproval.ApprovalID,
                divisionHeadApproval.CRID,
                divisionHeadApproval.StepID AS DivisionHeadTestingStepID,
                divisionHeadApproval.ApprovalDate,
                finalApproval.AssignedTo AS FinalApproverAssignedTo

            FROM CRManagementDB.dbo.Approval divisionHeadApproval

            INNER JOIN CRManagementDB.dbo.WorkflowStep divisionHeadStep
                ON divisionHeadStep.StepID = divisionHeadApproval.StepID

            OUTER APPLY
            (
                SELECT TOP 1
                    finalApproval.AssignedTo,
                    finalApproval.ApprovalID,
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

                var table = _connectionService.ReturnWithPara(
                    query,
                    parameters);

                var finalApprovalRows = table.AsEnumerable()
                    .Select(row => new FinalApprovalRow
                    {
                        ApprovalID = Convert.ToInt32(row["ApprovalID"]),

                        CRID = Convert.ToInt32(row["CRID"]),

                        DivisionHeadTestingStepID =
                            Convert.ToInt32(row["DivisionHeadTestingStepID"]),

                        FinalApproverAssignedTo =
                            Convert.ToInt32(row["FinalApproverAssignedTo"]),

                        ApprovalDate = row["ApprovalDate"] == DBNull.Value
                            ? (DateTime?)null
                            : Convert.ToDateTime(row["ApprovalDate"])
                    })
                    .ToList();

                Console.WriteLine(
                    $"[FinalApproval] Eligible records found: {finalApprovalRows.Count}");

                if (!finalApprovalRows.Any())
                {
                    Console.WriteLine(
                        "[FinalApproval] No final approval notifications required.");

                    return;
                }

                // Get related change requests.
                var crIds = finalApprovalRows
                    .Select(x => x.CRID)
                    .Distinct()
                    .ToList();

                var crLookup = GetChangeRequests(crIds);

                // Collect final approver and requester employee numbers.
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
                        Console.WriteLine(
                            $"[FinalApproval] Processing CRID={approval.CRID}, " +
                            $"ApprovalID={approval.ApprovalID}, " +
                            $"FinalApprover={approval.FinalApproverAssignedTo}");

                        // Get Change Request.
                        if (!crLookup.TryGetValue(
                                approval.CRID,
                                out var cr))
                        {
                            Console.WriteLine(
                                $"[FinalApproval] Change Request not found: {approval.CRID}");

                            continue;
                        }

                        var finalApproverUserName =
                            approval.FinalApproverAssignedTo.ToString();

                        // Get final approver details.
                        if (!userLookup.TryGetValue(
                                finalApproverUserName,
                                out var finalApproverUser) ||
                            string.IsNullOrWhiteSpace(finalApproverUser.Email))
                        {
                            Console.WriteLine(
                                $"[FinalApproval] Final approver email not found: " +
                                $"{finalApproverUserName}");

                            continue;
                        }

                        // Prevent duplicate notifications.
                        if (IsNotificationAlreadySent(
                                approval.CRID,
                                approval.FinalApproverAssignedTo,
                                approval.DivisionHeadTestingStepID,
                                "HODFinalApprovalRequired"))
                        {
                            Console.WriteLine(
                                $"[FinalApproval] Already notified. " +
                                $"CRID={approval.CRID}, " +
                                $"FinalApprover={approval.FinalApproverAssignedTo}");

                            continue;
                        }

                        // Populate CR details.
                        PopulateChangeRequest(
                            cr,
                            userLookup,
                            priorityLookup,
                            moduleLookup,
                            divisionLookup);

                        // Set final approver details for the email template.
                        cr.ApproverUserName =
                            $"{finalApproverUser.UserName} - {finalApproverUser.FullName}";

                        var emailRequest = new EmailRequest
                        {
                            To = finalApproverUser.Email,

                            Subject =
                                "CR Management System | HOD Final Approval Required",

                            TemplateName = HODFinalApprovalTemplate,

                            Model = approval.CRID,

                            CrModel = cr
                        };

                        Console.WriteLine(
                            $"[FinalApproval] Sending email to " +
                            $"{finalApproverUser.Email}");

                        // Send email.
                        await _emailService.SendAsync(emailRequest);

                        // Record notification only after successful sending.
                        InsertEmailNotification(
                            approval.CRID,
                            approval.FinalApproverAssignedTo,
                            approval.DivisionHeadTestingStepID,
                            finalApproverUser.Email,
                            "HODFinalApprovalRequired");

                        Console.WriteLine(
                            $"[FinalApproval] Email sent successfully. " +
                            $"CRID={approval.CRID}, " +
                            $"ApprovalID={approval.ApprovalID}, " +
                            $"Recipient={finalApproverUser.Email}");
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine(
                            $"[FinalApproval] Error for ApprovalID=" +
                            $"{approval.ApprovalID}: {ex}");
                    }
                }

                Console.WriteLine(
                    "[FinalApproval] Notification process completed.");
            }
            catch (Exception ex)
            {
                Console.WriteLine(
                    $"[FinalApproval] General error: {ex}");
            }
        }



        // ---------------------------------------------------------
        // APPROVAL FOR LIVE DEPLOYMENT NOTIFICATION
        //
        // Condition:
        // StepOrder 9 - Final Approval
        // IsApproved = 1
        //
        // Recipient:
        // Latest StepOrder 7 - Developer Implementation
        // AssignedTo
        //
        // Template:
        // ApprovalForLive.cshtml
        // ---------------------------------------------------------

        public async Task SendApprovalForLiveNotification()
        {
            try
            {
                Console.WriteLine(
                    "[ApprovalForLive] Starting notification process.");

                var query = @"
            SELECT
                finalApproval.ApprovalID,
                finalApproval.CRID,
                finalApproval.StepID AS FinalApprovalStepID,
                finalApproval.ApprovalDate,
                developerApproval.AssignedTo AS DeveloperAssignedTo

            FROM CRManagementDB.dbo.Approval finalApproval

            INNER JOIN CRManagementDB.dbo.WorkflowStep finalStep
                ON finalStep.StepID = finalApproval.StepID

            OUTER APPLY
            (
                SELECT TOP 1
                    devApproval.AssignedTo,
                    devApproval.AssignedDate,
                    devApproval.ApprovalID

                FROM CRManagementDB.dbo.Approval devApproval

                INNER JOIN CRManagementDB.dbo.WorkflowStep devStep
                    ON devStep.StepID = devApproval.StepID

                WHERE devApproval.CRID = finalApproval.CRID
                  AND devStep.StepOrder = @DeveloperImplementationStepOrder
                  AND devStep.WorkflowID = @WorkflowID
                  AND devStep.Active = 1
                  AND devApproval.Active = 1
                  AND devApproval.AssignedTo IS NOT NULL

                ORDER BY
                    devApproval.AssignedDate DESC,
                    devApproval.ApprovalID DESC

            ) developerApproval

            WHERE finalStep.StepOrder = @FinalApprovalStepOrder
              AND finalStep.WorkflowID = @WorkflowID
              AND finalStep.Active = 1
              AND finalApproval.IsApproved = 1
              AND finalApproval.Active = 1
              AND developerApproval.AssignedTo IS NOT NULL";

                var parameters = new DynamicParameters();

                parameters.Add(
                    "@FinalApprovalStepOrder",
                    FinalApprovalStepOrder);

                parameters.Add(
                    "@DeveloperImplementationStepOrder",
                    DeveloperImplementationStepOrder);

                parameters.Add("@WorkflowID", WorkflowID);

                var table = _connectionService.ReturnWithPara(
                    query,
                    parameters);

                var approvedRows = table.AsEnumerable()
                    .Select(row => new ApprovalForLiveRow
                    {
                        ApprovalID = Convert.ToInt32(row["ApprovalID"]),
                        CRID = Convert.ToInt32(row["CRID"]),
                        FinalApprovalStepID =
                            Convert.ToInt32(row["FinalApprovalStepID"]),
                        DeveloperAssignedTo =
                            Convert.ToInt32(row["DeveloperAssignedTo"]),
                        ApprovalDate = row["ApprovalDate"] == DBNull.Value
                            ? (DateTime?)null
                            : Convert.ToDateTime(row["ApprovalDate"])
                    })
                    .ToList();

                Console.WriteLine(
                    $"[ApprovalForLive] Approved records found: {approvedRows.Count}");

                if (!approvedRows.Any())
                {
                    Console.WriteLine(
                        "[ApprovalForLive] No notifications required.");
                    return;
                }

                var crIds = approvedRows
                    .Select(x => x.CRID)
                    .Distinct()
                    .ToList();

                var crLookup = GetChangeRequests(crIds);

                var allUserNames = approvedRows
                    .Select(x => x.DeveloperAssignedTo.ToString())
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

                foreach (var approval in approvedRows)
                {
                    try
                    {
                        Console.WriteLine(
                            $"[ApprovalForLive] Processing CRID={approval.CRID}, " +
                            $"ApprovalID={approval.ApprovalID}, " +
                            $"Developer={approval.DeveloperAssignedTo}");

                        if (!crLookup.TryGetValue(
                                approval.CRID,
                                out var cr))
                        {
                            Console.WriteLine(
                                $"[ApprovalForLive] Change Request not found: {approval.CRID}");
                            continue;
                        }

                        var developerUserName =
                            approval.DeveloperAssignedTo.ToString();

                        if (!userLookup.TryGetValue(
                                developerUserName,
                                out var developerUser) ||
                            string.IsNullOrWhiteSpace(developerUser.Email))
                        {
                            Console.WriteLine(
                                $"[ApprovalForLive] Developer email not found: {developerUserName}");
                            continue;
                        }

                        // Prevent duplicate notifications.
                        if (IsNotificationAlreadySent(
                                approval.CRID,
                                approval.DeveloperAssignedTo,
                                approval.FinalApprovalStepID,
                                "ApprovalForLive"))
                        {
                            Console.WriteLine(
                                $"[ApprovalForLive] Already notified. " +
                                $"CRID={approval.CRID}, " +
                                $"Developer={approval.DeveloperAssignedTo}");
                            continue;
                        }

                        PopulateChangeRequest(
                            cr,
                            userLookup,
                            priorityLookup,
                            moduleLookup,
                            divisionLookup);

                        cr.ApproverUserName =
                            $"{developerUser.UserName} - {developerUser.FullName}";

                        var emailRequest = new EmailRequest
                        {
                            To = developerUser.Email,
                            Subject =
                                "CR Management System | Final Approval Granted - Live Deployment",
                            TemplateName = ApprovalForLiveTemplate,
                            Model = approval.CRID,
                            CrModel = cr
                        };

                        Console.WriteLine(
                            $"[ApprovalForLive] Sending email to {developerUser.Email}");

                        await _emailService.SendAsync(emailRequest);

                        // Log only after successful email sending.
                        InsertEmailNotification(
                            approval.CRID,
                            approval.DeveloperAssignedTo,
                            approval.FinalApprovalStepID,
                            developerUser.Email,
                            "ApprovalForLive");

                        Console.WriteLine(
                            $"[ApprovalForLive] Email sent successfully. " +
                            $"CRID={approval.CRID}, " +
                            $"ApprovalID={approval.ApprovalID}, " +
                            $"Recipient={developerUser.Email}");
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine(
                            $"[ApprovalForLive] Error for ApprovalID=" +
                            $"{approval.ApprovalID}: {ex}");
                    }
                }

                Console.WriteLine(
                    "[ApprovalForLive] Notification process completed.");
            }
            catch (Exception ex)
            {
                Console.WriteLine(
                    $"[ApprovalForLive] General error: {ex}");
            }
        }


        // ---------------------------------------------------------
        // SUCCESSFULLY DEPLOYED NOTIFICATION
        //
        // Condition:
        // StepOrder = 10 - Release Closure
        // IsApproved = 1
        //
        // Recipients:
        // All distinct employees assigned to any approval step
        // for the same CRID throughout the workflow.
        //
        // Template:
        // SuccessfullyDeployed.cshtml
        // ---------------------------------------------------------

        public async Task SendSuccessfullyDeployedNotification()
        {
            try
            {
                Console.WriteLine(
                    "[SuccessfullyDeployed] Starting notification process.");

                // 1. Get completed Release Closure approvals.
                var completionQuery = @"
            SELECT
                a.ApprovalID,
                a.CRID,
                a.StepID AS ReleaseClosureStepID,
                a.ApprovalDate
            FROM CRManagementDB.dbo.Approval a
            INNER JOIN CRManagementDB.dbo.WorkflowStep ws
                ON ws.StepID = a.StepID
            WHERE ws.StepOrder = @ReleaseClosureStepOrder
              AND ws.WorkflowID = @WorkflowID
              AND ws.Active = 1
              AND a.IsApproved = 1
              AND a.Active = 1";

                var completionParameters = new DynamicParameters();

                completionParameters.Add(
                    "@ReleaseClosureStepOrder",
                    ReleaseClosureStepOrder);

                completionParameters.Add(
                    "@WorkflowID",
                    WorkflowID);

                var completionTable = _connectionService.ReturnWithPara(
                    completionQuery,
                    completionParameters);

                var completedRows = completionTable.AsEnumerable()
                    .Select(row => new ReleaseClosureRow
                    {
                        ApprovalID = Convert.ToInt32(row["ApprovalID"]),
                        CRID = Convert.ToInt32(row["CRID"]),
                        ReleaseClosureStepID =
                            Convert.ToInt32(row["ReleaseClosureStepID"]),
                        ApprovalDate = row["ApprovalDate"] == DBNull.Value
                            ? (DateTime?)null
                            : Convert.ToDateTime(row["ApprovalDate"])
                    })
                    .ToList();

                Console.WriteLine(
                    $"[SuccessfullyDeployed] Completed approvals found: {completedRows.Count}");

                if (!completedRows.Any())
                {
                    Console.WriteLine(
                        "[SuccessfullyDeployed] No completed CRs found.");

                    return;
                }

                // 2. Get distinct CRIDs.
                var crIds = completedRows
                    .Select(x => x.CRID)
                    .Distinct()
                    .ToList();

                // 3. Get ALL employees assigned to any step of each CR.
                //
                // Important:
                // We intentionally do not filter Approval.Active here.
                // This includes previous assignees whose approval records
                // may have been deactivated after reassignment.
                var recipientQuery = @"
            SELECT DISTINCT
                a.CRID,
                a.AssignedTo AS EmpNo
            FROM CRManagementDB.dbo.Approval a
            INNER JOIN CRManagementDB.dbo.WorkflowStep ws
                ON ws.StepID = a.StepID
            WHERE a.CRID IN @CRIds
              AND ws.WorkflowID = @WorkflowID
              AND ws.Active = 1
              AND a.AssignedTo IS NOT NULL
              AND a.AssignedTo > 0";

                var recipientParameters = new DynamicParameters();

                recipientParameters.Add("@CRIds", crIds);
                recipientParameters.Add("@WorkflowID", WorkflowID);

                var recipientTable = _connectionService.ReturnWithPara(
                    recipientQuery,
                    recipientParameters);

                var recipients = recipientTable.AsEnumerable()
                    .Select(row => new CompletionRecipientRow
                    {
                        CRID = Convert.ToInt32(row["CRID"]),
                        EmpNo = Convert.ToInt32(row["EmpNo"])
                    })
                    .ToList();

                Console.WriteLine(
                    $"[SuccessfullyDeployed] Assigned employee records found: {recipients.Count}");

                if (!recipients.Any())
                {
                    Console.WriteLine(
                        "[SuccessfullyDeployed] No assigned employees found.");

                    return;
                }

                // 4. Get all Change Requests.
                var crLookup = GetChangeRequests(crIds);

                // 5. Get all employee numbers.
                // Include requester usernames as well, in case the requester
                // is not assigned to an approval step.
                var allUserNames = recipients
                    .Select(x => x.EmpNo.ToString())
                    .Union(
                        crLookup.Values
                            .Select(x => x.UserName)
                            .Where(x => !string.IsNullOrWhiteSpace(x)),
                        StringComparer.OrdinalIgnoreCase)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                var userLookup = GetUsers(allUserNames);

                // 6. Get reference data.
                var priorityLookup = GetPriorities();
                var moduleLookup = GetModules();
                var divisionLookup = GetDivisions();

                // 7. Process each completed CR.
                foreach (var completedApproval in completedRows)
                {
                    try
                    {
                        Console.WriteLine(
                            $"[SuccessfullyDeployed] Processing CRID={completedApproval.CRID}, " +
                            $"ApprovalID={completedApproval.ApprovalID}");

                        if (!crLookup.TryGetValue(
                                completedApproval.CRID,
                                out var cr))
                        {
                            Console.WriteLine(
                                $"[SuccessfullyDeployed] CR not found: {completedApproval.CRID}");

                            continue;
                        }

                        // Get all unique recipients for this CR.
                        var crRecipients = recipients
                            .Where(x => x.CRID == completedApproval.CRID)
                            .Select(x => x.EmpNo)
                            .Distinct()
                            .ToList();

                        if (!crRecipients.Any())
                        {
                            Console.WriteLine(
                                $"[SuccessfullyDeployed] No recipients for CRID={completedApproval.CRID}");

                            continue;
                        }

                        // Populate CR details once for this CR.
                        PopulateChangeRequest(
                            cr,
                            userLookup,
                            priorityLookup,
                            moduleLookup,
                            divisionLookup);

                        // 8. Send an email to every assigned employee.
                        foreach (var empNo in crRecipients)
                        {
                            try
                            {
                                var userName = empNo.ToString();

                                // Get recipient details.
                                if (!userLookup.TryGetValue(
                                        userName,
                                        out var recipientUser) ||
                                    string.IsNullOrWhiteSpace(recipientUser.Email))
                                {
                                    Console.WriteLine(
                                        $"[SuccessfullyDeployed] Active user/email not found: {userName}");

                                    continue;
                                }

                                // 9. Prevent duplicate notifications.
                                //
                                // Uses the Release Closure StepID and notification type.
                                // Each employee receives this notification only once
                                // for the same CRID.
                                if (IsNotificationAlreadySent(
                                        completedApproval.CRID,
                                        empNo,
                                        completedApproval.ReleaseClosureStepID,
                                        "SuccessfullyDeployed"))
                                {
                                    Console.WriteLine(
                                        $"[SuccessfullyDeployed] Already notified. " +
                                        $"CRID={completedApproval.CRID}, EmpNo={empNo}");

                                    continue;
                                }

                                // Set recipient name for templates that use
                                // ApproverUserName.
                                cr.ApproverUserName =
                                    $"{recipientUser.UserName} - {recipientUser.FullName}";

                                var emailRequest = new EmailRequest
                                {
                                    To = recipientUser.Email,

                                    Subject =
                                        "CR Management System | Change Request Successfully Deployed",

                                    TemplateName = SuccessfullyDeployedTemplate,

                                    Model = completedApproval.CRID,

                                    CrModel = cr
                                };

                                Console.WriteLine(
                                    $"[SuccessfullyDeployed] Sending email to " +
                                    $"{recipientUser.Email} (EmpNo: {empNo})");

                                // 10. Send email.
                                await _emailService.SendAsync(emailRequest);

                                // 11. Insert notification record only after
                                // successful email sending.
                                InsertEmailNotification(
                                    completedApproval.CRID,
                                    empNo,
                                    completedApproval.ReleaseClosureStepID,
                                    recipientUser.Email,
                                    "SuccessfullyDeployed");

                                Console.WriteLine(
                                    $"[SuccessfullyDeployed] Email sent successfully. " +
                                    $"CRID={completedApproval.CRID}, " +
                                    $"ApprovalID={completedApproval.ApprovalID}, " +
                                    $"EmpNo={empNo}, " +
                                    $"To={recipientUser.Email}");
                            }
                            catch (Exception ex)
                            {
                                Console.WriteLine(
                                    $"[SuccessfullyDeployed] Failed for CRID=" +
                                    $"{completedApproval.CRID}, EmpNo={empNo}: {ex}");
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine(
                            $"[SuccessfullyDeployed] Error processing CRID=" +
                            $"{completedApproval.CRID}: {ex}");
                    }
                }

                Console.WriteLine(
                    "[SuccessfullyDeployed] Notification process completed.");
            }
            catch (Exception ex)
            {
                Console.WriteLine(
                    $"[SuccessfullyDeployed] General error: {ex}");
            }
        }




        // ---------------------------------------------------------
        // 5. ASSIGNED NOTIFICATION METHODS
        // ---------------------------------------------------------

        public async Task NotifyDivisionHeadApprovalAssignedAsync(
            int crId, int approvalId, int assignedToUserId)
        {
            await NotifyStepAssignedAsync(
                crId, approvalId, assignedToUserId,
                DivisionHeadStepOrder,
                DivisionHeadApprovalTemplate,
                "CR Management System | Pending Division Head Approval",
                "DivisionHeadAssigned");
        }

        public async Task NotifyAssessmentAssignedAsync(
            int crId, int approvalId, int assignedToUserId)
        {
            await NotifyStepAssignedAsync(
                crId, approvalId, assignedToUserId,
                DeveloperDocumentationStepOrder,
                AssessmentTemplate,
                "CR Management System | Developer Documentation Assigned",
                "AssessmentAssigned");
        }


        public Task NotifyTesterAssignedAsync(
            int crId,
            int approvalId,
            int assignedToUserId)
        {
            Console.WriteLine(
                $"[TesterAssignment] Immediate notification skipped. " +
                $"CRID={crId}, ApprovalID={approvalId}. " +
                "Email will be sent after StepOrder 7 is approved.");

            return Task.CompletedTask;
        }


        public async Task NotifySecurityAssignedAsync(
            int crId, int approvalId, int assignedToUserId)
        {
            await NotifyStepAssignedAsync(
                crId, approvalId, assignedToUserId,
                SecurityStepOrder,
                SecurityTemplate,
                "CR Management System | IS Security Approval Required",
                "SecurityAssigned");
        }

        public async Task NotifyDivisionHeadSecurityApprovalAssignedAsync(
            int crId, int approvalId, int assignedToUserId)
        {
            await NotifyStepAssignedAsync(
                crId, approvalId, assignedToUserId,
                DivisionHeadSecurityStepOrder,
                DivisionHeadSecurityApprovalTemplate,
                "CR Management System | Pending Division Head Security Approval",
                "DivisionHeadSecurityAssigned");
        }

        public async Task NotifyDeveloperImplementationAssignedAsync(
            int crId, int approvalId, int assignedToUserId)
        {
            await NotifyStepAssignedAsync(
                crId, approvalId, assignedToUserId,
                DeveloperImplementationStepOrder,
                DeveloperImplementationApprovalTemplate,
                "CR Management System | Development Approved - Implementation Required",
                "DeveloperImplementationAssigned");
        }

        // ---------------------------------------------------------
        // 6. COMMON ASSIGNED NOTIFICATION METHOD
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
                    Convert.ToInt32(approvalTable.Rows[0][0]) == 0)
                {
                    Console.WriteLine(
                        $"[{logTag}] Approval not found, inactive, or already processed. " +
                        $"ApprovalID={approvalId}");
                    return;
                }

                var stepId = GetStepIdByOrder(stepOrder);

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

                var userNames = new List<string> { assignedToUserName };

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
        // 7. CHANGE REQUEST DISPLAY PROPERTIES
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

            if (!string.IsNullOrWhiteSpace(cr.UserName) &&
                userLookup.TryGetValue(cr.UserName, out var requester))
            {
                cr.RequestedBy =
                    $"{cr.UserName} - {requester.FullName}";
            }
            else
            {
                cr.RequestedBy = cr.UserName ?? "-";
            }
        }

        // ---------------------------------------------------------
        // 8. WORKFLOW STEP HELPERS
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

            var table = _connectionService.ReturnWithPara(
                query, parameters);

            if (table.Rows.Count == 0)
                return 0;

            return Convert.ToInt32(table.Rows[0]["StepID"]);
        }

        // ---------------------------------------------------------
        // 9. CHECK EXISTING NOTIFICATIONS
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

            var table = _connectionService.ReturnWithPara(
                query, parameters);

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
                  AND (
                        e.NotificationType = 'ApprovalNotification'
                        OR e.NotificationType IS NULL
                      )";

            var parameters = new DynamicParameters();
            parameters.Add("@CRIds", crIds);
            parameters.Add("@WorkflowID", WorkflowID);

            var table = _connectionService.ReturnWithPara(
                query, parameters);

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
        // 10. INSERT EMAIL NOTIFICATION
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
        // 11. GET USERS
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
                    continue;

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
        // 12. GET CHANGE REQUESTS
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
        // 13. REFERENCE DATA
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
    }
}
