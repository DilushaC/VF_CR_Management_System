using Dapper;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using System;
using System.Collections.Generic;
using System.Data;
using System.Diagnostics.Metrics;
using System.Linq;
using System.Net.NetworkInformation;
using System.Reflection;
using System.Reflection.Metadata;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Tasks;
using System.Transactions;
using VF_CR_Management_System.Business.ConnectionHandler;
using VF_CR_Management_System.Data.Models;
using static System.Runtime.InteropServices.JavaScript.JSType;
using VF_CR_Management_System.Business.EmailHandler;
using Microsoft.AspNetCore.Http;

namespace VF_CR_Management_System.Business.ChangeRequestHandler
{
    public class ChangeRequestService : IChangeRequestService
    {
        private static string ToJson(object obj) => obj == null ? null : JsonSerializer.Serialize(obj);
        private readonly _ConnectionService _connectionService;
        private readonly string _attachmentRootFolder;
        private readonly IApprovalNotifier _approvalNotifier;
        private readonly VF_CR_Management_System.Business.EmailHandler.IEmailService _emailService;
        private readonly IHttpContextAccessor _httpContextAccessor;
        // Whitelist of tables (and their PK column) that participate in full-row
        // before/after audit snapshots. ChangeRequest is now included here so every
        // workflow action captures ALL columns of the CR row, not just the fields
        // that particular method happened to touch.
        private static readonly (string Table, string Key)[] AuditedTables = new[]
        {
            (Table: "ChangeRequest", Key: "CRID"),
            (Table: "Approval", Key: "ApprovalID"),
            (Table: "Attachment", Key: "AttachmentID"),
            (Table: "Testing", Key: "TestID"),
            (Table: "Deployment", Key: "DeploymentID")
        };

        public ChangeRequestService(VF_CR_Management_System.Business.EmailHandler.IEmailService emailService,
            _ConnectionService connectionService, IHttpContextAccessor httpContextAccessor,
            IConfiguration configuration,
            IApprovalNotifier approvalNotifier)
        {
            _connectionService = connectionService;
            _approvalNotifier = approvalNotifier;
            _emailService = emailService;
            _httpContextAccessor = httpContextAccessor;
            _attachmentRootFolder = configuration["AttachmentSettings:RootFolder"]
                ?? throw new InvalidOperationException("AttachmentSettings:RootFolder is not configured.");
        }

        public async Task<int> CreateChangeRequestAsync(IFormCollection collection, string empId)
        {
            if (!int.TryParse(collection["StatusID"], out var statusId))
            {
                throw new ArgumentException("Missing or invalid status.");
            }

            bool isSubmit = statusId == 2;

            int.TryParse(collection["ChangeTypeID"], out var changeTypeId);
            int.TryParse(collection["PriorityID"], out var priorityId);
            var changeTitle = collection["ChangeTitle"].ToString();
            var summary = collection["Summary"].ToString();
            var otherChangeType = collection["OtherChangeType"].ToString();
            int.TryParse(collection["DivisionID"], out var divisionId);
            int.TryParse(collection["ModuleID"], out var moduleId);

            var approverIdRaw = collection["ApproverID"].ToString();
            int approverId = 0;
            bool hasApprover = int.TryParse(approverIdRaw, out approverId);

            if (isSubmit)
            {
                if (changeTypeId <= 0)
                    throw new ArgumentException("Please select a change type.");
                if (priorityId <= 0)
                    throw new ArgumentException("Please select a change priority.");
                if (string.IsNullOrWhiteSpace(changeTitle))
                    throw new ArgumentException("Please provide a Change Title");
                if (string.IsNullOrWhiteSpace(summary))
                    throw new ArgumentException("Please provide a change summary and business justification.");
                if (changeTypeId == 5 && string.IsNullOrWhiteSpace(otherChangeType))
                    throw new ArgumentException("Please specify the change type.");
                if (divisionId <= 0)
                    throw new ArgumentException("Please select a Division.");
                if (moduleId <= 0)
                    throw new ArgumentException("Please select a Module.");
                if (!hasApprover)
                    throw new ArgumentException("Please select a Approver.");
            }

            const string crSql = @"
                INSERT INTO ChangeRequest
                    (CRNumber, RequesterUserName, ChangeTitle, Summary, ChangeTypeID, OtherType, PriorityID, DivisionID, ModuleID, 
                     RequestedDate, StatusID, Active)
                VALUES
                    (@CRNumber, @RequesterUserName, @ChangeTitle, @Summary, @ChangeTypeID, @OtherType, @PriorityID, @DivisionID, @ModuleID,
                     @RequestedDate, @StatusID, @Active);
                SELECT CAST(SCOPE_IDENTITY() AS INT);";

            const int maxAttempts = 5;
            int newCrId = 0;

            for (int attempt = 1; attempt <= maxAttempts; attempt++)
            {
                var crNumber = statusId == 2
                    ? GenerateNextCrNumber()
                    : $"Waiting-{Guid.NewGuid():N}".Substring(0, 16);

                var crParameters = new DynamicParameters();
                crParameters.Add("@CRNumber", crNumber);
                crParameters.Add("@RequesterUserName", empId);
                crParameters.Add("@ChangeTitle", changeTitle);
                crParameters.Add("@Summary", summary);
                crParameters.Add("@ChangeTypeID", changeTypeId > 0 ? (int?)changeTypeId : null);
                crParameters.Add("@OtherType", otherChangeType);
                crParameters.Add("@PriorityID", priorityId > 0 ? (int?)priorityId : null);
                crParameters.Add("@ModuleID", moduleId > 0 ? (int?)moduleId : null);
                crParameters.Add("@DivisionID", divisionId > 0 ? (int?)divisionId : null);
                crParameters.Add("@RequestedDate", DateTime.Now);
                crParameters.Add("@StatusID", statusId);
                crParameters.Add("@Active", true);

                try
                {
                    var scalarResult = _connectionService.ExecuteScalar(crSql, crParameters);
                    newCrId = scalarResult != null ? Convert.ToInt32(scalarResult) : 0;
                    break; // success
                }
                catch (Exception ex) when (attempt < maxAttempts && IsDuplicateCrNumberError(ex))
                {
                    continue;
                }
            }

            if (newCrId <= 0)
                return 0;

            // Full-row audit for the brand-new ChangeRequest: there is no "before" state
            // (it didn't exist), so we snapshot before (empty/absent) and after (the full
            // inserted row) and let the diff-based writer log every column.
            var relatedAuditBeforeCreate = CaptureRelatedAuditSnapshot(newCrId);

            if (hasApprover)
            {
                // 1. Fetch the WorkflowID for "Development CR Workflow"
                const string getWorkflowIdSql = @"
                    SELECT TOP 1 WorkflowID 
                    FROM Workflow 
                    WHERE WorkflowName = 'Development CR Workflow' AND Active = 1;";

                var workflowIdObj = _connectionService.ExecuteScalar(getWorkflowIdSql);

                if (workflowIdObj == null || workflowIdObj == DBNull.Value)
                {
                    throw new InvalidOperationException("Workflow 'Development CR Workflow' was not found or is inactive.");
                }

                int workflowId = Convert.ToInt32(workflowIdObj);

                // 2. Fetch the StepID for StepOrder 1 within that workflow
                const string getStepIdSql = @"
                    SELECT TOP 1 StepID 
                    FROM WorkflowStep 
                    WHERE StepOrder = 1 AND Active = 1 AND WorkflowID = @WorkflowID;";

                var stepIdParams = new DynamicParameters();
                stepIdParams.Add("@WorkflowID", workflowId);
                var stepIdObj = _connectionService.ExecuteScalar(getStepIdSql, stepIdParams);

                if (stepIdObj == null || stepIdObj == DBNull.Value)
                {
                    throw new InvalidOperationException("Workflow step with StepOrder 1 was not found or is inactive for the Development CR Workflow.");
                }

                int targetStepId = Convert.ToInt32(stepIdObj);

                // 3. Insert into Approval table using the dynamically fetched StepID
                const string approvalSql = @"
                    INSERT INTO Approval
                        (CRID, StepID, AssignedBy, AssignedTo, AssignedDate, Active)
                    VALUES
                        (@CRID, @StepID, @AssignedBy, @AssignedTo, @AssignedDate, @Active);
                    SELECT CAST(SCOPE_IDENTITY() AS INT);";

                var approvalParameters = new DynamicParameters();
                approvalParameters.Add("@CRID", newCrId);
                approvalParameters.Add("@StepID", targetStepId);
                approvalParameters.Add("@AssignedBy", empId);
                approvalParameters.Add("@AssignedTo", approverId);
                approvalParameters.Add("@AssignedDate", DateTime.Now);
                approvalParameters.Add("@Active", true);

                var approvalIdResult = _connectionService.ExecuteScalar(approvalSql, approvalParameters);
                int approvalId = approvalIdResult == null || approvalIdResult == DBNull.Value ? 0 : Convert.ToInt32(approvalIdResult);
                int approvalRowsAffected = approvalId > 0 ? 1 : 0;

                WriteRelatedTableAuditChanges(relatedAuditBeforeCreate, newCrId, empId, "Create");

                //if (approvalId > 0)
                //{
                //    // Best-effort notification; NotifyDivisionHeadApprovalAssignedAsync swallows
                //    // its own exceptions so a mail failure can never fail CR creation.
                //    await _approvalNotifier.NotifyDivisionHeadApprovalAssignedAsync(newCrId, approvalId, approverId);
                //}

                var cr = GetChangeRequest(Convert.ToInt32(newCrId));

                var RequestedUser = GetUser(empId);
                var AssignToUser = GetUser(Convert.ToString(approverId));

                cr.RequestedBy = RequestedUser.FullName;
                cr.ApproverUserName = AssignToUser.FullName;

                // Get the user assigned to StepOrder 1 for this CR
                const string getStep1AssigneeSql = @"
                    SELECT TOP 1 AssignedBy
                    FROM Approval
                    WHERE CRID = @CRID
                      AND StepID = @StepID
                      AND Active = 1
                    ORDER BY ApprovalID DESC;";

                var step1Params = new DynamicParameters();
                step1Params.Add("@CRID", newCrId);
                step1Params.Add("@StepID", targetStepId);

                var step1AssigneeId = Convert.ToString(
                    _connectionService.ExecuteScalar(getStep1AssigneeSql, step1Params)
                );

                var step1Assignee = !string.IsNullOrWhiteSpace(step1AssigneeId)
                    ? GetUser(step1AssigneeId)
                    : null;

                if (cr == null)
                {
                    Console.WriteLine(
                        $"[Reminder] Change Request not found: {newCrId}");
                    return 0;
                }

                List<string> ccEmails = new List<string>
                {
                    "dilushac@vallibelfinance.com",
                    "nipunish@vallibelfinance.com"
                };

                // Add StepOrder 1 assigned user's email
                if (step1Assignee != null &&
                    !string.IsNullOrWhiteSpace(step1Assignee.Email) &&
                    !ccEmails.Contains(step1Assignee.Email, StringComparer.OrdinalIgnoreCase))
                {
                    ccEmails.Add(step1Assignee.Email);
                }
                var request = new EmailRequest
                {
                    To = AssignToUser.Email,
                    Subject = "Change Request | Divisional Head Approval - Notification",
                    TemplateName = "DivisionHeadApproval",
                    ccEmailsModel = ccEmails,
                    Model = newCrId,
                    CrModel = cr
                };

                await _emailService.SendAsync(request);

                //InsertEmailNotification(
                //    newCrId,
                //    approverId.ToString(),
                //    targetStepId,
                //    AssignToUser.Email,
                //    "Create CR");

                return approvalRowsAffected > 0 ? newCrId : 0;

            }

            WriteRelatedTableAuditChanges(relatedAuditBeforeCreate, newCrId, empId, "Create");

            return newCrId;
        }

        private class UserInfo
        {
            public string UserName { get; set; }
            public string FullName { get; set; }
            public string Email { get; set; }
        }

        private UserInfo? GetUser(string userName)
        {
            if (string.IsNullOrWhiteSpace(userName))
                return null;

            var query = @"
                    SELECT TOP 1
                        UserName,
                        FirstName,
                        LastName,
                        Email
                    FROM UserManagementRevamp.dbo.Users
                    WHERE UserName = @UserName
                      AND IsActive = 1;";

            var parameters = new DynamicParameters();
            parameters.Add("@UserName", userName);

            var table = _connectionService.ReturnWithPara2(
                query, parameters);

            if (table == null || table.Rows.Count == 0)
                return null;

            DataRow row = table.Rows[0];

            var firstName = row["FirstName"]?.ToString() ?? "";
            var lastName = row["LastName"]?.ToString() ?? "";

            return new UserInfo
            {
                UserName = row["UserName"]?.ToString(),
                FullName = $"{firstName} {lastName}".Trim(),
                Email = row["Email"]?.ToString()
            };
        }

        private const int WorkflowID = 3;


        private ChangeRequest? GetChangeRequest(int crId)
        {
            try
            {
                var query = @"
                    SELECT TOP 1
                        CRID,
                        CRNumber,
                        ChangeTitle,
                        D.DivisionName AS Division,
                        M.ModuleName AS Module,
                        P.PriorityName AS Priority,
                        RequestedDate,
                        RequesterUserName AS UserName
                    FROM CRManagementDB.dbo.ChangeRequest AS CR
		            INNER JOIN Division  AS D ON D.DivisionID = CR.DivisionID
		            INNER JOIN Module AS M ON M.ModuleID = CR.ModuleID
		            INNER JOIN Priority AS P ON P.PriorityID = CR.PriorityID
                    WHERE CRID = @CRID
                      AND  CR.Active = 1
                    ORDER BY CRID DESC;";

                var parameters = new DynamicParameters();
                parameters.Add("@CRID", crId);

                return _connectionService.Query<ChangeRequest>(
                    query, parameters
                ).FirstOrDefault();
            }
            catch (Exception ex)
            {

                throw;
            }
        }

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


        public async Task<ChangeRequest> GetChangeRequestByIdAsync(int crId)
        {
            if (crId <= 0)
                throw new ArgumentException("Invalid Change Request.");

            const string sql = @"
                SELECT
                    cr.CRID,
                    cr.CRNumber,
                    cr.Summary,
                    cr.ChangeTitle,
                    cr.ChangeTypeID,
                    cr.OtherType AS OtherChangeType,
                    cr.ActivitiesTasks,
                    cr.FixedAssets,
                    cr.VendorID,
                    cr.ProposalNumber,
                    cr.RiskAssessment,
                    cr.SecurityRequirements,
                    cr.SecurityRisksIdentified,
                    cr.RiskTreatmentControls,
                    cr.DependenciesImpact,
                    cr.ImpactID,
                    ci.ImpactName     AS ChangeImpact,
                    ct.ChangeTypeName AS ChangeType,
                    cr.PriorityID,
                    p.PriorityName    AS Priority,
                    cr.DivisionID,
                    dv.DivisionName   AS Division,
                    cr.ModuleID,
                    m.ModuleName      AS Module,
                    cr.StatusID,
                    s.StatusName      AS Status,
                    cr.WorkflowID,
                    cr.RequesterUserName AS RequestedBy,
                    cr.RequestedDate,
                    cr.DueDate
                FROM [CRManagementDB].[dbo].[ChangeRequest] cr
                LEFT JOIN [CRManagementDB].[dbo].[ChangeType]   ct ON ct.ChangeTypeID = cr.ChangeTypeID
                LEFT JOIN [CRManagementDB].[dbo].[Priority]     p  ON p.PriorityID   = cr.PriorityID
                LEFT JOIN [CRManagementDB].[dbo].[Division]     dv ON dv.DivisionID  = cr.DivisionID
                LEFT JOIN [CRManagementDB].[dbo].[Module]       m  ON m.ModuleID     = cr.ModuleID
                LEFT JOIN [CRManagementDB].[dbo].[CRStatus]     s  ON s.StatusID     = cr.StatusID
                LEFT JOIN [CRManagementDB].[dbo].[ChangeImpact] ci ON ci.ImpactID    = cr.ImpactID
                WHERE cr.Active = 1
                  AND cr.CRID = @CRID";

            var result = _connectionService.Query<ChangeRequest>(sql, new { CRID = crId });
            var changeRequest = result.FirstOrDefault();

            if (changeRequest == null)
                return null;

            const string stepsQuery = @"
                    SELECT  
                        A.ApprovalID,
                        WS.StepID,
                        WS.StepOrder,
                        WS.StepName,
                        A.AssignedBy,
                        A.AssignedTo,
                        A.AssignedDate,
                        A.TargetDate,
                        A.Decision,
                        A.ApprovalDate,
                        A.IsApproved
                    FROM Approval A
                    INNER JOIN [WorkflowStep] WS ON WS.StepID = A.StepID
                    INNER JOIN ChangeRequest CR ON CR.CRID = A.CRID
                    WHERE A.CRID = @CRID
                      AND A.Active = 1
                   ORDER BY
                    CASE WHEN A.ApprovalDate IS NULL THEN 1 ELSE 0 END,
                    A.ApprovalDate,
                    A.ApprovalID";

            var wflow = changeRequest.WorkflowID > 0 ? changeRequest.WorkflowID : 3;

            var stepParams = new DynamicParameters();
            stepParams.Add("@CRID", crId);

            var stepsTable = _connectionService.ReturnWithPara(stepsQuery, stepParams);

            changeRequest.StepAssignments = stepsTable.AsEnumerable()
                .Select(r => new WorkflowStepAssignment
                {
                    StepID = r.Field<int>("StepID"),
                    StepOrder = r.Field<int>("StepOrder"),
                    StepName = r.Field<string>("StepName"),
                    AssignedBy = r.Field<string>("AssignedBy"),
                    AssignedTo = r.Field<string>("AssignedTo"),
                    AssignedDate = r.Field<DateTime?>("AssignedDate"),
                    TargetDate = r.Field<DateTime?>("TargetDate"),
                    Decision = r.Field<string>("Decision"),
                    ApprovalDate = r.Field<DateTime?>("ApprovalDate"),   // <-- the fix: now mapped
                    IsApproved = r.Field<bool?>("IsApproved")
                })
                .ToList();

            // ---------- Resolve full names (requester + every assigned user) ----------
            var userNames = changeRequest.StepAssignments
                .Select(x => x.AssignedTo)
                .Append(changeRequest.RequestedBy)
                .Where(u => !string.IsNullOrWhiteSpace(u))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (userNames.Any())
            {
                const string usersQuery = @"
                    SELECT UserName, FirstName, LastName
                    FROM Users
                    WHERE UserName IN @UserNames";

                var userParams = new DynamicParameters();
                userParams.Add("@UserNames", userNames);

                var usersTable = _connectionService.ReturnWithPara2(usersQuery, userParams);

                var nameLookup = usersTable.AsEnumerable()
                    .GroupBy(r => r.Field<string>("UserName"), StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(
                        g => g.Key,
                        g =>
                        {
                            var r = g.First();
                            return $"{r.Field<string>("FirstName")} {r.Field<string>("LastName")}".Trim();
                        },
                        StringComparer.OrdinalIgnoreCase);

                string ResolveName(string userName) =>
                    !string.IsNullOrWhiteSpace(userName) &&
                    nameLookup.TryGetValue(userName, out var full) &&
                    !string.IsNullOrWhiteSpace(full)
                        ? full
                        : userName;

                changeRequest.RequestedBy = ResolveName(changeRequest.RequestedBy);

                foreach (var step in changeRequest.StepAssignments)
                    step.AssignedToName = ResolveName(step.AssignedTo);
            }

            // ---------- Map each workflow step to its named property (by StepName) ----------
            string Key(string s) => (s ?? string.Empty).Replace(" ", string.Empty);

            string GetAssigneeByStepName(string stepName) =>
                changeRequest.StepAssignments
                    .FirstOrDefault(s => string.Equals(Key(s.StepName), Key(stepName), StringComparison.OrdinalIgnoreCase))
                    ?.AssignedToName;

            changeRequest.ApproverUserName = GetAssigneeByStepName("Division Head Approval");
            changeRequest.AssessmentUserName = new[] { "Developer Documentation" }
             .Select(GetAssigneeByStepName)
             .FirstOrDefault(name => !string.IsNullOrWhiteSpace(name));
            changeRequest.SecurityUserName = GetAssigneeByStepName("Security");
            changeRequest.TestingUserName = GetAssigneeByStepName("Testing");
            changeRequest.FinalApproverUserName = GetAssigneeByStepName("Final Approval");
            changeRequest.TesterUserName = GetAssigneeByStepName("TesterAssignment");
            changeRequest.TestingApproverUserName = GetAssigneeByStepName("TestingApproval");

            // ---------- Testing records ----------
            const string testingQuery = @"
                SELECT TestID, CRID, TestCycleNumber, TestResult, UATLink, TestingDate, IsPassed, ReturnedFrom, Active
                FROM [CRManagementDB].[dbo].[Testing]
                WHERE CRID = @CRID AND Active = 1
                ORDER BY TestCycleNumber DESC";

            var testingParams = new DynamicParameters();
            testingParams.Add("@CRID", crId);

            var testingTable = _connectionService.ReturnWithPara(testingQuery, testingParams);

            changeRequest.Tests = testingTable.AsEnumerable()
                .Select(r => new Testing
                {
                    TestID = r.Field<int>("TestID"),
                    CRID = r.Field<int>("CRID"),
                    TestCycleNumber = r.Field<int>("TestCycleNumber"),
                    TestResult = r.Field<string>("TestResult"),
                    UATLink = r.Field<string>("UATLink"),
                    TestingDate = r.Field<DateTime?>("TestingDate"),
                    IsPassed = r.Field<bool?>("IsPassed"),
                    ReturnedFrom = r.Field<string>("ReturnedFrom"),
                    Active = r.Field<bool>("Active")
                }).ToList();

            return changeRequest;
        }

        public Task<IEnumerable<Attachment>> GetAttachmentsByCrIdAsync(int crId)
        {
            if (crId <= 0)
                throw new ArgumentException("Invalid Change Request.");

            const string sql = @"
                SELECT
                    a.AttachmentID,
                    a.CRID,
                    a.FileName,
                    a.FilePath,
                    a.UploadedBy,
                    a.UploadedDate,
                    a.Active,
                    t.AttachmentName AS AttachmentTypeName
                FROM [CRManagementDB].[dbo].[Attachment] a
                LEFT JOIN [CRManagementDB].[dbo].[AttachmentType] t
                    ON t.AttachmentTypeID = a.AttachmentTypeID
                WHERE a.CRID = @CRID
                  AND a.Active = 1
                ORDER BY a.UploadedDate DESC";

            var result = _connectionService.Query<Attachment>(sql, new { CRID = crId })
                            ?? Enumerable.Empty<Attachment>();

            return Task.FromResult(result);
        }

        public Task<Attachment> GetAttachmentByIdAsync(int attachmentId)
        {
            if (attachmentId <= 0)
                throw new ArgumentException("Invalid attachment.");

            const string sql = @"
                SELECT
                    a.AttachmentID,
                    a.CRID,
                    a.FileName,
                    a.FilePath,
                    a.UploadedBy,
                    a.UploadedDate,
                    a.Active,
                    t.AttachmentName AS AttachmentTypeName
                FROM [CRManagementDB].[dbo].[Attachment] a
                LEFT JOIN [CRManagementDB].[dbo].[AttachmentType] t
                    ON t.AttachmentTypeID = a.AttachmentTypeID
                WHERE a.AttachmentID = @AttachmentID
                  AND a.Active = 1";

            var result = _connectionService.Query<Attachment>(sql, new { AttachmentID = attachmentId });
            var attachment = result?.FirstOrDefault();

            return Task.FromResult(attachment);
        }

        public async Task<string> GetAssignedApproverUserNameAsync(int crId)
        {
            if (crId <= 0)
                throw new ArgumentException("Invalid Change Request.");

            const int assignStepId = 7;

            const string sql = @"
                SELECT TOP 1 AssignedTo
                FROM [CRManagementDB].[dbo].[Approval]
                WHERE CRID = @CRID
                  AND StepID = @StepID
                  AND Active = 1
                ORDER BY AssignedDate DESC";

            var result = _connectionService.ExecuteScalar(sql, new { CRID = crId, StepID = assignStepId });
            return result != null && result != DBNull.Value ? result.ToString() : null;
        }
        public async Task<bool> UpdateChangeRequestAsync(int crId, IFormCollection collection, string userName, string empId)
        {
            var relatedAuditBefore = CaptureRelatedAuditSnapshot(crId);
            if (crId <= 0)
                throw new ArgumentException("Invalid Change Request.");

            if (!int.TryParse(collection["StatusID"], out var incomingStatusId))
            {
                incomingStatusId = 1; // default to draft if not present
            }

            bool isSubmit = incomingStatusId == 2;

            int.TryParse(collection["ChangeTypeID"], out var changeTypeId);
            int.TryParse(collection["PriorityID"], out var priorityId);
            var changeTitle = collection["ChangeTitle"].ToString();
            var summary = collection["Summary"].ToString();
            var otherChangeType = collection["OtherChangeType"].ToString();
            int.TryParse(collection["DivisionID"], out var divisionId);
            int.TryParse(collection["ModuleID"], out var moduleId);

            var approverIdRaw = collection["ApproverID"].ToString();
            int approverId = 0;
            bool hasApprover = int.TryParse(approverIdRaw, out approverId);

            if (isSubmit)
            {
                if (changeTypeId <= 0)
                    throw new ArgumentException("Please select a change type.");
                if (priorityId <= 0)
                    throw new ArgumentException("Please select a change priority.");
                if (string.IsNullOrWhiteSpace(changeTitle))
                    throw new ArgumentException("Please provide a Change Request Title");
                if (string.IsNullOrWhiteSpace(summary))
                    throw new ArgumentException("Please provide a change summary and business justification.");
                if (changeTypeId == 5 && string.IsNullOrWhiteSpace(otherChangeType))
                    throw new ArgumentException("Please specify the change type.");
                if (divisionId <= 0)
                    throw new ArgumentException("Please select a DIvision.");
                if (moduleId <= 0)
                    throw new ArgumentException("Please select a Module.");
                if (!hasApprover)
                    throw new ArgumentException("Please select a Approver.");
            }

            const int draftStatusId = 1;

            const string updateCrSql = @"
                UPDATE ChangeRequest
                SET Summary      = @Summary,
                    ChangeTitle  = @ChangeTitle,
                    ChangeTypeID = @ChangeTypeID,
                    OtherType    = @OtherType,
                    PriorityID   = @PriorityID,
                    ModuleID     = @ModuleID,
                    DivisionID     = @DivisionID,
                    StatusID     = @StatusID
                WHERE CRID = @CRID
                  AND Active = 1
                  AND CRNumber LIKE 'Waiting-%'";

            var crParameters = new DynamicParameters();
            crParameters.Add("@Summary", summary);
            crParameters.Add("@ChangeTitle", changeTitle);
            crParameters.Add("@ChangeTypeID", changeTypeId > 0 ? (int?)changeTypeId : null);
            crParameters.Add("@OtherType", otherChangeType);
            crParameters.Add("@PriorityID", priorityId > 0 ? (int?)priorityId : null);
            crParameters.Add("@DivisionID", divisionId > 0 ? (int?)divisionId : null);
            crParameters.Add("@ModuleID", moduleId > 0 ? (int?)moduleId : null);
            crParameters.Add("@StatusID", draftStatusId);
            crParameters.Add("@CRID", crId);

            int crRowsAffected = _connectionService.ExecuteWithPara(updateCrSql, crParameters);

            if (crRowsAffected <= 0)
                return false;

            int assignStepId = 0;

            if (hasApprover)
            {
                const string getStepIdSql = @"
                    SELECT TOP 1 StepID 
                    FROM WorkflowStep 
                    WHERE StepName LIKE '%Division Head Approval%' AND Active = 1
                    ORDER BY StepOrder ASC;";

                var stepIdObj = _connectionService.ExecuteScalar(getStepIdSql);

                if (stepIdObj == null || stepIdObj == DBNull.Value)
                {
                    throw new InvalidOperationException("Workflow step for 'Division Head' approval was not found or is inactive.");
                }

                assignStepId = Convert.ToInt32(stepIdObj);

                // 2. Attempt to update existing active record
                const string updateApprovalSql = @"
                    UPDATE Approval
                    SET AssignedBy   = @AssignedBy,
                        AssignedTo   = @AssignedTo,
                        AssignedDate = @AssignedDate
                    WHERE CRID = @CRID
                      AND StepID = @StepID
                      AND Active = 1";

                var approvalParameters = new DynamicParameters();
                approvalParameters.Add("@AssignedBy", empId);
                approvalParameters.Add("@AssignedTo", approverId);
                approvalParameters.Add("@AssignedDate", DateTime.Now);
                approvalParameters.Add("@CRID", crId);
                approvalParameters.Add("@StepID", assignStepId);

                int approvalRowsAffected = _connectionService.ExecuteWithPara(updateApprovalSql, approvalParameters);

                // 3. Fallback to insert if no record was updated
                if (approvalRowsAffected <= 0)
                {
                    const string insertApprovalSql = @"
                        INSERT INTO Approval
                            (CRID, StepID, AssignedBy, AssignedTo, AssignedDate, Active)
                        VALUES
                            (@CRID, @StepID, @AssignedBy, @AssignedTo, @AssignedDate, @Active)";

                    var insertParameters = new DynamicParameters();
                    insertParameters.Add("@CRID", crId);
                    insertParameters.Add("@StepID", assignStepId);
                    insertParameters.Add("@AssignedBy", empId);
                    insertParameters.Add("@AssignedTo", approverId);
                    insertParameters.Add("@AssignedDate", DateTime.Now);
                    insertParameters.Add("@Active", true);

                    _connectionService.ExecuteWithPara(insertApprovalSql, insertParameters);
                }
            }

            WriteRelatedTableAuditChanges(relatedAuditBefore, crId, empId, "Update");

            // Send email only when the Change Request is submitted
            if (isSubmit)
            {
                var cr = GetChangeRequest(crId);

                if (cr == null)
                {
                    Console.WriteLine(
                        $"[Update] Change Request not found: {crId}");
                    return false;
                }

                var requestedUser = GetUser(empId);
                var assignToUser = GetUser(Convert.ToString(approverId));

                if (requestedUser == null)
                {
                    Console.WriteLine($"[Update] Requester not found: {empId}");
                    return false;
                }

                if (assignToUser == null)
                {
                    Console.WriteLine($"[Update] Approver not found: {approverId}");
                    return false;
                }

                cr.RequestedBy = requestedUser.FullName;
                cr.ApproverUserName = assignToUser.FullName;

                List<string> ccEmails = new List<string>
                {
                    "dilushac@vallibelfinance.com",
                    "nipunish@vallibelfinance.com"
                };

                var request = new EmailRequest
                {
                    To = assignToUser.Email,
                    Subject = "Change Request | Divisional Head Approval - Notification",
                    TemplateName = "DivisionHeadApproval",
                    ccEmailsModel = ccEmails,
                    Model = crId,
                    CrModel = cr
                };

                await _emailService.SendAsync(request);
                //InsertEmailNotification(
                //    crId,
                //    approverId.ToString(),
                //    assignStepId,
                //    assignToUser.Email,
                //    "Update CR");
            }

            return true;
        }

        //private void InsertEmailNotification(
        //    int crId,
        //    string empNo,
        //    int stepId,
        //    string emailTo,
        //    string notificationType)
        //{
        //    if (crId <= 0)
        //        throw new ArgumentOutOfRangeException(nameof(crId));

        //    if (!int.TryParse(CleanEmployeeIdForNotification(empNo), out var numericEmpNo))
        //        throw new ArgumentException(
        //            $"Employee number '{empNo}' is not a valid integer for EmailNotification.",
        //            nameof(empNo));

        //    if (stepId <= 0)
        //        throw new ArgumentException("A valid WorkflowStep StepID is required.", nameof(stepId));

        //    if (string.IsNullOrWhiteSpace(emailTo))
        //        throw new ArgumentException("Email recipient is required.", nameof(emailTo));

        //    const string sql = @"
        //        INSERT INTO [CRManagementDB].[dbo].[EmailNotification]
        //            (CRID, EmpNo, EmailTo, SentDate, StepID, NotificationType, Active)
        //        VALUES
        //            (@CRID, @EmpNo, @EmailTo, @SentDate, @StepID, @NotificationType, 1);";

        //    var parameters = new DynamicParameters();
        //    parameters.Add("@CRID", crId);
        //    parameters.Add("@EmpNo", numericEmpNo);
        //    parameters.Add("@EmailTo", emailTo.Trim());
        //    parameters.Add("@SentDate", DateTime.Now);
        //    parameters.Add("@StepID", stepId);
        //    parameters.Add("@NotificationType", notificationType);

        //    _connectionService.ExecuteWithPara(sql, parameters);
        //}

        private static string CleanEmployeeIdForNotification(string value)
        {
            value = (value ?? string.Empty).Trim();

            int slashIndex = value.LastIndexOf('\\');
            if (slashIndex >= 0)
                value = value.Substring(slashIndex + 1);

            int separatorIndex = value.IndexOf(" - ", StringComparison.Ordinal);
            if (separatorIndex >= 0)
                value = value.Substring(0, separatorIndex);

            return value.Trim();
        }

        private static bool IsDuplicateCrNumberError(Exception ex)
        {
            for (var current = ex; current != null; current = current.InnerException)
            {
                if (current is SqlException sqlEx && (sqlEx.Number == 2627 || sqlEx.Number == 2601))
                    return true;

                if (current.Message != null &&
                    current.Message.IndexOf("UNIQUE KEY constraint", StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;
            }
            return false;
        }

        private string GenerateNextCrNumber()
        {
            var now = DateTime.Now;
            var year = now.Year;
            var month = now.Month;
            var prefix = $"CR/{year}/{month:D2}/";

            const string maxSql = @"
                SELECT MAX(CAST(RIGHT(CRNumber, 3) AS INT))
                FROM ChangeRequest
                WHERE CRNumber LIKE @Prefix + '%'";

            var result = _connectionService.ExecuteScalar(maxSql, new { Prefix = prefix });
            var lastNumber = (result != null && result != DBNull.Value) ? Convert.ToInt32(result) : 0;

            return $"{prefix}{(lastNumber + 1):D3}";   // <-- D3, not D5
        }

        public async Task<bool> ApproveChangeRequestAsync(int crId, int approverId, int testerId, string approvedByEmpId)
        {
            var relatedAuditBefore = CaptureRelatedAuditSnapshot(crId);
            if (crId <= 0)
                throw new ArgumentException("Invalid Change Request.");
            if (approverId <= 0)
                throw new ArgumentException("Please select a valid user to assign.");
            if (testerId <= 0)
                throw new ArgumentException("Please select a valid QA user to assign.");

            const string updateApprovalSql = @"
                UPDATE Approval
                SET IsApproved = 1,
                    ApprovalDate = @ApprovalDate,
                    Decision = 'Division Head Approved'
                WHERE CRID = @CRID
                  AND Active = 1";

            var updateApprovalParameters = new DynamicParameters();
            updateApprovalParameters.Add("@CRID", crId);
            updateApprovalParameters.Add("@ApprovalDate", DateTime.Now);

            int approvalRowsAffected = _connectionService.ExecuteWithPara(updateApprovalSql, updateApprovalParameters);

            if (approvalRowsAffected <= 0)
                return false;

            const string getStatusIdSql = @"
                SELECT TOP 1 StatusID
                FROM [CRManagementDB].[dbo].[CRStatus]
                WHERE StatusName LIKE '%Approved%' AND Active = 1";

            var statusIdObj = _connectionService.ExecuteScalar(getStatusIdSql);

            if (statusIdObj == null || statusIdObj == DBNull.Value)
            {
                throw new InvalidOperationException("Status 'Approved' was not found or is inactive in CRStatus table.");
            }

            int approvedStatusId = Convert.ToInt32(statusIdObj);

            const string updateStatusSql = @"
                UPDATE ChangeRequest
                SET StatusID = @StatusID
                WHERE CRID = @CRID";

            var statusParameters = new DynamicParameters();
            statusParameters.Add("@StatusID", approvedStatusId);
            statusParameters.Add("@CRID", crId);

            int statusRowsAffected = _connectionService.ExecuteWithPara(updateStatusSql, statusParameters);

            if (statusRowsAffected <= 0)
                return false;

            // Fetch the WorkflowID for "Development CR Workflow"
            const string getWorkflowIdSql = @"
                SELECT TOP 1 WorkflowID 
                FROM Workflow 
                WHERE WorkflowName = 'Development CR Workflow' AND Active = 1;";

            var workflowIdObj = _connectionService.ExecuteScalar(getWorkflowIdSql);

            if (workflowIdObj == null || workflowIdObj == DBNull.Value)
            {
                throw new InvalidOperationException("Workflow 'Development CR Workflow' was not found or is inactive.");
            }

            int workflowId = Convert.ToInt32(workflowIdObj);

            // Step Order 2 -> Developer Documentation
            const string getAssessmentStepIdSql = @"
                SELECT TOP 1 StepID
                FROM [CRManagementDB].[dbo].[WorkflowStep]
                WHERE StepOrder = 2 AND Active = 1 AND WorkflowID = @WorkflowID";

            var assessmentStepParams = new DynamicParameters();
            assessmentStepParams.Add("@WorkflowID", workflowId);
            var stepIdObj = _connectionService.ExecuteScalar(getAssessmentStepIdSql, assessmentStepParams);

            if (stepIdObj == null || stepIdObj == DBNull.Value)
            {
                throw new InvalidOperationException("Workflow step with StepOrder 2 was not found or is inactive for the Development CR Workflow.");
            }

            int assessmentStepId = Convert.ToInt32(stepIdObj);

            // Step Order 3 -> Testing
            const string getTestingStepIdSql = @"
                SELECT TOP 1 StepID
                FROM [CRManagementDB].[dbo].[WorkflowStep]
                WHERE StepOrder = 3 AND Active = 1 AND WorkflowID = @WorkflowID";

            var testingStepParams = new DynamicParameters();
            testingStepParams.Add("@WorkflowID", workflowId);
            var testingStepIdObj = _connectionService.ExecuteScalar(getTestingStepIdSql, testingStepParams);

            if (testingStepIdObj == null || testingStepIdObj == DBNull.Value)
            {
                throw new InvalidOperationException("Workflow step with StepOrder 3 was not found or is inactive for the Development CR Workflow.");
            }

            int testingStepId = Convert.ToInt32(testingStepIdObj);

            // Changed: now returns the new ApprovalID (via SCOPE_IDENTITY) instead of just
            // being executed for its row count, so we can pass it to the notifier.
            const string insertNextStepSql = @"
                INSERT INTO Approval
                    (CRID, StepID, AssignedBy, AssignedTo, AssignedDate, Active)
                VALUES
                    (@CRID, @StepID, @AssignedBy, @AssignedTo, @AssignedDate, @Active);
                SELECT CAST(SCOPE_IDENTITY() AS INT);";

            int InsertApproval(int stepId, int assignedTo)
            {
                var p = new DynamicParameters();
                p.Add("@CRID", crId);
                p.Add("@StepID", stepId);
                p.Add("@AssignedBy", approvedByEmpId);
                p.Add("@AssignedTo", assignedTo);
                p.Add("@AssignedDate", DateTime.Now);
                p.Add("@Active", true);

                var result = _connectionService.ExecuteScalar(insertNextStepSql, p);
                return result != null && result != DBNull.Value ? Convert.ToInt32(result) : 0;
            }

            int assessmentApprovalId = InsertApproval(assessmentStepId, approverId);
            int testingApprovalId = InsertApproval(testingStepId, testerId);

            WriteRelatedTableAuditChanges(relatedAuditBefore, crId, approvedByEmpId, "Approve");

            bool approveSuccess = assessmentApprovalId > 0 && testingApprovalId > 0;

            if (approveSuccess)
            {
                // Get Step Order 1 assigned-by and assigned-to users
                const string getStep1UsersSql = @"
                    SELECT AssignedBy, AssignedTo
                    FROM Approval A
                    INNER JOIN WorkflowStep WS ON A.StepID = WS.StepID
                    WHERE A.CRID = @CRID
                      AND WS.WorkflowID = @WorkflowID
                      AND WS.StepOrder = 1
                      AND WS.Active = 1
                      AND A.Active = 1;";

                var step1Params = new DynamicParameters();
                step1Params.Add("@CRID", crId);
                step1Params.Add("@WorkflowID", workflowId);

                var step1UsersTable = _connectionService.ReturnWithPara(
                    getStep1UsersSql, step1Params);

                var step1EmployeeIds = new HashSet<string>(
                    StringComparer.OrdinalIgnoreCase);

                if (step1UsersTable != null)
                {
                    foreach (DataRow row in step1UsersTable.Rows)
                    {
                        string assignedBy = row["AssignedBy"]?.ToString()?.Trim();
                        string assignedTo = row["AssignedTo"]?.ToString()?.Trim();

                        if (!string.IsNullOrWhiteSpace(assignedBy))
                            step1EmployeeIds.Add(assignedBy);

                        if (!string.IsNullOrWhiteSpace(assignedTo))
                            step1EmployeeIds.Add(assignedTo);
                    }
                }

                var cr = GetChangeRequest(crId);

                if (cr == null)
                {
                    Console.WriteLine($"[Approve] Change Request not found: {crId}");
                    return false;
                }

                var assignedToUser = GetUser(Convert.ToString(approverId));

                if (assignedToUser == null)
                {
                    Console.WriteLine(
                        $"[Approve] StepOrder 2 assigned user not found: {approverId}");
                    return false;
                }

                var requestedUser = GetUser(approvedByEmpId);

                cr.RequestedBy = requestedUser?.FullName ?? "";
                cr.ApproverUserName = assignedToUser.FullName;

                // Prepare CC emails
                List<string> ccEmails = new List<string>
                {
                    "dilushac@vallibelfinance.com",
                    "nipunish@vallibelfinance.com"
                };

                // Add Step Order 1 AssignedBy and AssignedTo emails
                foreach (string employeeId in step1EmployeeIds)
                {
                    var user = GetUser(employeeId);

                    if (user != null && !string.IsNullOrWhiteSpace(user.Email))
                    {
                        ccEmails.Add(user.Email.Trim());
                    }
                }

                // Remove duplicate and empty email addresses
                ccEmails = ccEmails
                    .Where(email => !string.IsNullOrWhiteSpace(email))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                var request = new EmailRequest
                {
                    To = assignedToUser.Email,
                    Subject = "CR Management System | Developer Documentation Assigned - Notification",
                    TemplateName = "DeveloperDocumentation",
                    ccEmailsModel = ccEmails,
                    Model = crId,
                    CrModel = cr
                };

                await _emailService.SendAsync(request);
                //InsertEmailNotification(
                //    crId, approverId.ToString(), assessmentStepId,
                //    assignedToUser.Email, "DeveloperDocumentation");
            }

            return approveSuccess;
        }
        public async Task<IEnumerable<ChangeRequest>> GetAllChangeRequestsDraftsAsync(string empNo)
        {
            const string sql = @"
                SELECT
                    cr.CRID,
                    cr.CRNumber,
                    cr.ChangeTitle,
                    cr.Summary,
                    ct.ChangeTypeName AS ChangeType,
                    p.PriorityName AS Priority,
                    cr.DivisionID,
                    d.DivisionName AS Division,
                    cr.ModuleID,
                    m.ModuleName AS Module,
                    s.StatusName AS Status,
                    cr.RequesterUserName AS RequestedBy,
                    App.AssignedTo AS ApproverUserName,
                    cr.RequestedDate
                FROM [CRManagementDB].[dbo].[ChangeRequest] AS cr
                OUTER APPLY (
                    SELECT TOP 1 a.AssignedTo
                    FROM [CRManagementDB].[dbo].[Approval] AS a
                    WHERE a.CRID = cr.CRID
                      AND a.Active = 1
                    ORDER BY a.ApprovalID DESC
                ) AS App
                LEFT JOIN [CRManagementDB].[dbo].[ChangeType] AS ct
                    ON ct.ChangeTypeID = cr.ChangeTypeID
                LEFT JOIN [CRManagementDB].[dbo].[Priority] AS p
                    ON p.PriorityID = cr.PriorityID
                LEFT JOIN [CRManagementDB].[dbo].[Division] AS d
                    ON d.DivisionID = cr.DivisionID
                LEFT JOIN [CRManagementDB].[dbo].[Module] AS m
                    ON m.ModuleID = cr.ModuleID
                LEFT JOIN [CRManagementDB].[dbo].[CRStatus] AS s
                    ON s.StatusID = cr.StatusID
                WHERE cr.Active = 1
                    AND cr.RequesterUserName = @EmpNo
                ORDER BY
                    cr.CRID DESC;";
            var changeRequests = _connectionService.Query<ChangeRequest>(
                sql,
                new
                {
                    EmpNo = empNo
                }).ToList();

            if (!changeRequests.Any())
                return changeRequests;

            // 3. Resolve Full Names and prepend UserName/EmpNo from Users Table
            var userNames = changeRequests
                .SelectMany(cr => new[] { cr.RequestedBy, cr.ApproverUserName })
                .Where(u => !string.IsNullOrWhiteSpace(u))
                .Distinct()
                .ToList();

            if (userNames.Any())
            {
                const string usersQuery = @"
                    SELECT UserName, FirstName, LastName
                    FROM Users
                    WHERE UserName IN @UserNames";

                var userParams = new DynamicParameters();
                userParams.Add("@UserNames", userNames);

                var usersTable = _connectionService.ReturnWithPara2(usersQuery, userParams);

                var nameLookup = usersTable.AsEnumerable()
                    .ToDictionary(
                        r => r.Field<string>("UserName"),
                        r =>
                        {
                            var uName = r.Field<string>("UserName");
                            var fullName = $"{r.Field<string?>("FirstName")} {r.Field<string?>("LastName")}".Trim();
                            return string.IsNullOrWhiteSpace(fullName) ? uName : $"{uName} - {fullName}";
                        },
                        StringComparer.OrdinalIgnoreCase);

                foreach (var cr in changeRequests)
                {
                    if (!string.IsNullOrWhiteSpace(cr.RequestedBy) &&
                        nameLookup.TryGetValue(cr.RequestedBy, out var requesterFormattedName))
                    {
                        cr.RequestedBy = requesterFormattedName;
                    }

                    if (!string.IsNullOrWhiteSpace(cr.ApproverUserName) &&
                        nameLookup.TryGetValue(cr.ApproverUserName, out var approverFormattedName))
                    {
                        cr.ApproverUserName = approverFormattedName;
                    }
                }
            }

            return changeRequests;
        }

        public async Task<IEnumerable<ChangeRequest>> GetAllChangeRequestsAssignedByMeAsync(string empNo)
        {
            const string sql = @"
                SELECT
                    x.CRID,
                    x.CRNumber,
                    x.ChangeTitle,
                    x.Summary,
                    x.ChangeType,
                    x.Priority,
                    x.DivisionID,
                    x.Division,
                    x.ModuleID,
                    x.Module,
                    x.Status,
                    x.RequestedBy,
                    x.ApproverUserName,
                    x.RequestedDate
                FROM (
                    SELECT
                        cr.CRID,
                        cr.CRNumber,
                        cr.ChangeTitle,
                        cr.Summary,
                        ct.ChangeTypeName AS ChangeType,
                        p.PriorityName    AS Priority,
                        cr.DivisionID,
                        d.DivisionName    AS Division,
                        cr.ModuleID,
                        m.ModuleName      AS Module,
                        s.StatusName      AS Status,
                        cr.RequesterUserName AS RequestedBy,
                        App.AssignedTo    AS ApproverUserName,
                        cr.RequestedDate,
                        ROW_NUMBER() OVER (PARTITION BY cr.CRID ORDER BY App.ApprovalID DESC) AS rn
                    FROM [CRManagementDB].[dbo].[Approval] AS App
                    INNER JOIN [CRManagementDB].[dbo].[ChangeRequest] AS cr ON App.CRID = cr.CRID
                    LEFT JOIN [CRManagementDB].[dbo].[ChangeType] AS ct ON ct.ChangeTypeID = cr.ChangeTypeID
                    LEFT JOIN [CRManagementDB].[dbo].[Priority]   AS p  ON p.PriorityID   = cr.PriorityID
                    LEFT JOIN [CRManagementDB].[dbo].[Division]   AS d  ON d.DivisionID   = cr.DivisionID
                    LEFT JOIN [CRManagementDB].[dbo].[Module]     AS m  ON m.ModuleID     = cr.ModuleID
                    LEFT JOIN [CRManagementDB].[dbo].[CRStatus]   AS s  ON s.StatusID     = cr.StatusID
                    WHERE App.AssignedBy = @EmpNo
                      AND App.Active = 1
                      AND cr.Active = 1
                ) AS x
                WHERE x.rn = 1
                ORDER BY x.CRNumber DESC;";

            var changeRequests = _connectionService.Query<ChangeRequest>(
                sql,
                new { EmpNo = empNo }).ToList();

            if (!changeRequests.Any())
                return changeRequests;

            var userNames = changeRequests
                .SelectMany(cr => new[] { cr.RequestedBy, cr.ApproverUserName })
                .Where(u => !string.IsNullOrWhiteSpace(u))
                .Distinct()
                .ToList();

            if (userNames.Any())
            {
                const string usersQuery = @"
            SELECT UserName, FirstName, LastName
            FROM Users
            WHERE UserName IN @UserNames";

                var userParams = new DynamicParameters();
                userParams.Add("@UserNames", userNames);

                var usersTable = _connectionService.ReturnWithPara2(usersQuery, userParams);

                var nameLookup = usersTable.AsEnumerable()
                    .ToDictionary(
                        r => r.Field<string>("UserName"),
                        r =>
                        {
                            var uName = r.Field<string>("UserName");
                            var fullName = $"{r.Field<string?>("FirstName")} {r.Field<string?>("LastName")}".Trim();
                            return string.IsNullOrWhiteSpace(fullName) ? uName : $"{uName} - {fullName}";
                        },
                        StringComparer.OrdinalIgnoreCase);

                foreach (var cr in changeRequests)
                {
                    if (!string.IsNullOrWhiteSpace(cr.RequestedBy) &&
                        nameLookup.TryGetValue(cr.RequestedBy, out var requesterFormattedName))
                    {
                        cr.RequestedBy = requesterFormattedName;
                    }

                    if (!string.IsNullOrWhiteSpace(cr.ApproverUserName) &&
                        nameLookup.TryGetValue(cr.ApproverUserName, out var approverFormattedName))
                    {
                        cr.ApproverUserName = approverFormattedName;
                    }
                }
            }

            return changeRequests;
        }

        public async Task<IEnumerable<ChangeRequest>> GetAllChangeRequestsAssignedToMeAsync(string empNo)
        {
            const string sql = @"
                WITH LatestApprovalPerCR AS (
                    SELECT
                        AP.ApprovalID, AP.CRID, AP.AssignedTo, AP.IsApproved,
                        ROW_NUMBER() OVER (PARTITION BY AP.CRID ORDER BY AP.ApprovalID DESC) AS RowNum
                    FROM [CRManagementDB].[dbo].[Approval] AS AP
                    WHERE AP.Active = 1
                )
                SELECT
                    x.CRID,
                    x.CRNumber,
                    x.ChangeTitle,
                    x.Summary,
                    x.ChangeType,
                    x.Priority,
                    x.DivisionID,
                    x.Division,
                    x.ModuleID,
                    x.Module,
                    x.Status,
                    x.RequestedBy,
                    x.ApproverUserName,
                    x.RequestedDate,
                    x.ApprovalID,
                    x.StepID,
                    x.StepName,
                    x.IsApproved,
                    x.Decision,
                    x.ApprovalDate,
                    CASE
                        WHEN x.IsApproved IS NULL THEN 'Pending'
                        WHEN x.IsApproved = 1    THEN 'Attended'
                        WHEN x.IsApproved = 0    THEN 'Rejected'
                    END AS ApprovalStatus,
                    CASE WHEN p.CRID IS NOT NULL THEN 1 ELSE 0 END AS IsPendingForMe
                FROM (
                    SELECT
                        cr.CRID,
                        cr.CRNumber,
                        cr.ChangeTitle,
                        cr.Summary,
                        ct.ChangeTypeName AS ChangeType,
                        p.PriorityName    AS Priority,
                        cr.DivisionID,
                        d.DivisionName    AS Division,
                        cr.ModuleID,
                        m.ModuleName      AS Module,
                        s.StatusName      AS Status,
                        cr.RequesterUserName AS RequestedBy,
                        App.AssignedTo    AS ApproverUserName,
                        cr.RequestedDate,
                        App.ApprovalID,
                        App.StepID,
                        ws.StepName,
                        App.IsApproved,
                        App.Decision,
                        App.ApprovalDate,
                        ROW_NUMBER() OVER (PARTITION BY cr.CRID, App.AssignedTo ORDER BY App.ApprovalID DESC) AS rn
                    FROM [CRManagementDB].[dbo].[Approval] AS App
                    INNER JOIN [CRManagementDB].[dbo].[ChangeRequest] AS cr ON App.CRID = cr.CRID
                    LEFT JOIN [CRManagementDB].[dbo].[ChangeType] AS ct ON ct.ChangeTypeID = cr.ChangeTypeID
                    LEFT JOIN [CRManagementDB].[dbo].[Priority]   AS p  ON p.PriorityID   = cr.PriorityID
                    LEFT JOIN [CRManagementDB].[dbo].[Division]   AS d  ON d.DivisionID   = cr.DivisionID
                    LEFT JOIN [CRManagementDB].[dbo].[Module]     AS m  ON m.ModuleID     = cr.ModuleID
                    LEFT JOIN [CRManagementDB].[dbo].[CRStatus]   AS s  ON s.StatusID     = cr.StatusID
                    LEFT JOIN [dbo].[WorkflowStep] AS ws ON ws.StepID = App.StepID
                    WHERE App.AssignedTo = @EmpNo
                      AND App.Active = 1
                      AND cr.Active = 1
                ) AS x
                LEFT JOIN LatestApprovalPerCR p
                    ON p.CRID = x.CRID
                    AND p.RowNum = 1
                    AND p.IsApproved IS NULL
                    AND p.AssignedTo = @EmpNo
                WHERE x.rn = 1
                ORDER BY
                    IsPendingForMe DESC,
                    x.RequestedDate DESC;";

            var changeRequests = _connectionService.Query<ChangeRequest>(
                sql,
                new { EmpNo = empNo }).ToList();

            if (!changeRequests.Any())
                return changeRequests;

            var userNames = changeRequests
                .SelectMany(cr => new[] { cr.RequestedBy, cr.ApproverUserName })
                .Where(u => !string.IsNullOrWhiteSpace(u))
                .Distinct()
                .ToList();

            if (userNames.Any())
            {
                const string usersQuery = @"
                    SELECT UserName, FirstName, LastName
                    FROM Users
                    WHERE UserName IN @UserNames";

                var userParams = new DynamicParameters();
                userParams.Add("@UserNames", userNames);

                var usersTable = _connectionService.ReturnWithPara2(usersQuery, userParams);

                var nameLookup = usersTable.AsEnumerable()
                    .ToDictionary(
                        r => r.Field<string>("UserName"),
                        r =>
                        {
                            var uName = r.Field<string>("UserName");
                            var fullName = $"{r.Field<string?>("FirstName")} {r.Field<string?>("LastName")}".Trim();
                            return string.IsNullOrWhiteSpace(fullName) ? uName : $"{uName} - {fullName}";
                        },
                        StringComparer.OrdinalIgnoreCase);

                foreach (var cr in changeRequests)
                {
                    if (!string.IsNullOrWhiteSpace(cr.RequestedBy) &&
                        nameLookup.TryGetValue(cr.RequestedBy, out var requesterFormattedName))
                    {
                        cr.RequestedBy = requesterFormattedName;
                    }

                    if (!string.IsNullOrWhiteSpace(cr.ApproverUserName) &&
                        nameLookup.TryGetValue(cr.ApproverUserName, out var approverFormattedName))
                    {
                        cr.ApproverUserName = approverFormattedName;
                    }
                }
            }

            return changeRequests;
        }
        public async Task<IEnumerable<ChangeRequest>> GetAllChangeRequestsSubmissionsAsync(string empNo)
        {
            // 1. Division Head Approval StepID
            const string getStepSql = @"
                SELECT TOP 1 StepID 
                FROM [CRManagementDB].[dbo].[WorkflowStep] 
                WHERE StepName LIKE '%Division Head Approval%' AND Active = 1
                ORDER BY StepOrder ASC";

            var stepIdObj = _connectionService.ExecuteScalar(getStepSql);

            if (stepIdObj == null || stepIdObj == DBNull.Value)
            {
                throw new InvalidOperationException("Workflow step 'Division Head Approval' was not found or is inactive.");
            }

            int departmentHeadStepId = Convert.ToInt32(stepIdObj);

            // 2. Fetch all non-Draft StatusIDs
            const string getStatusIdsSql = @"
                SELECT StatusID 
                FROM [CRManagementDB].[dbo].[CRStatus] 
                WHERE StatusName != 'Draft'
                AND Active = 1";

            var statusTable = _connectionService.ReturnWithPara(getStatusIdsSql, null);
            var statusIds = statusTable.AsEnumerable()
                .Select(r => r.Field<int>("StatusID"))
                .ToList();

            if (!statusIds.Any())
            {
                return Enumerable.Empty<ChangeRequest>();
            }

            const string sql = @"
                    SELECT
                    cr.CRID,
                    cr.CRNumber,
                    cr.ChangeTitle,
                    cr.Summary,
                    ct.ChangeTypeName AS ChangeType,
                    p.PriorityName AS Priority,
                    cr.DivisionID,
                    d.DivisionName AS Division,
                    cr.ModuleID,
                    m.ModuleName AS Module,
                    s.StatusName AS Status,
                    cr.RequesterUserName AS RequestedBy,
                    App.AssignedTo AS ApproverUserName,
                    cr.RequestedDate
                FROM [dbo].[Approval] AS App
                INNER JOIN [CRManagementDB].[dbo].[ChangeRequest] AS cr ON App.CRID = cr.CRID
                LEFT JOIN [CRManagementDB].[dbo].[ChangeType] AS ct ON ct.ChangeTypeID = cr.ChangeTypeID
                LEFT JOIN [CRManagementDB].[dbo].[Priority] AS p ON p.PriorityID = cr.PriorityID
                LEFT JOIN [CRManagementDB].[dbo].[Division] AS d ON d.DivisionID = cr.DivisionID
                LEFT JOIN [CRManagementDB].[dbo].[Module] AS m ON m.ModuleID = cr.ModuleID
                LEFT JOIN [CRManagementDB].[dbo].[CRStatus] AS s ON s.StatusID = cr.StatusID
                WHERE cr.Active = 1
                    AND App.Active = 1
                    AND App.StepID = @StepID
                    AND App.AssignedTo = @EmpNo
                    AND cr.StatusID IN @StatusIDs
                ORDER BY
                    cr.CRNumber DESC;";

            var changeRequests = _connectionService.Query<ChangeRequest>(
                sql,
                new
                {
                    EmpNo = empNo,
                    StepID = departmentHeadStepId,
                    StatusIDs = statusIds
                }).ToList();

            if (!changeRequests.Any())
                return changeRequests;

            // 4. Resolve Full Names for Requesters and Approvers
            var userNames = changeRequests
                .SelectMany(cr => new[] { cr.RequestedBy, cr.ApproverUserName })
                .Where(u => !string.IsNullOrWhiteSpace(u))
                .Distinct()
                .ToList();

            if (userNames.Any())
            {
                const string usersQuery = @"
                    SELECT UserName, FirstName, LastName
                    FROM Users
                    WHERE UserName IN @UserNames";

                var userParams = new DynamicParameters();
                userParams.Add("@UserNames", userNames);

                var usersTable = _connectionService.ReturnWithPara2(usersQuery, userParams);

                var nameLookup = usersTable.AsEnumerable()
                    .ToDictionary(
                        r => r.Field<string>("UserName"),
                        r =>
                        {
                            var uName = r.Field<string>("UserName");
                            var fullName = $"{r.Field<string?>("FirstName")} {r.Field<string?>("LastName")}".Trim();
                            return string.IsNullOrWhiteSpace(fullName) ? uName : $"{uName} - {fullName}";
                        },
                        StringComparer.OrdinalIgnoreCase);

                foreach (var cr in changeRequests)
                {
                    if (!string.IsNullOrWhiteSpace(cr.RequestedBy) &&
                        nameLookup.TryGetValue(cr.RequestedBy, out var requesterFormattedName))
                    {
                        cr.RequestedBy = requesterFormattedName;
                    }

                    if (!string.IsNullOrWhiteSpace(cr.ApproverUserName) &&
                        nameLookup.TryGetValue(cr.ApproverUserName, out var approverFormattedName))
                    {
                        cr.ApproverUserName = approverFormattedName;
                    }
                }
            }

            return changeRequests;
        }

        public async Task<IEnumerable<ChangeRequest>> GetAllChangeRequestsRejectionsAsync(string empNo)
        {
            // 1. Fetch the Rejected StatusID dynamically from CRStatus table
            const string getRejectedStatusIdSql = @"
                SELECT TOP 1 StatusID
                FROM [CRManagementDB].[dbo].[CRStatus]
                WHERE StatusName LIKE '%Reject%' AND Active = 1";

            var statusIdObj = _connectionService.ExecuteScalar(getRejectedStatusIdSql);

            if (statusIdObj == null || statusIdObj == DBNull.Value)
            {
                throw new InvalidOperationException("Status 'Rejected' was not found or is inactive in CRStatus table.");
            }

            int rejectedStatusId = Convert.ToInt32(statusIdObj);

            // 2. Fetch Change Requests matching the Rejected Status and Approval conditions
            const string sql = @"
                SELECT
                    cr.CRID,
                    cr.CRNumber,
                    cr.ChangeTitle,
                    cr.Summary,
                    ct.ChangeTypeName AS ChangeType,
                    p.PriorityName AS Priority,
                    cr.DivisionID,
                    d.DivisionName AS Division,
                    cr.ModuleID,
                    m.ModuleName AS Module,
                    s.StatusName AS Status,
                    cr.RequesterUserName AS RequestedBy,
                    App.AssignedTo AS ApproverUserName,
                    cr.RequestedDate
                FROM [dbo].[Approval] AS App
                INNER JOIN [CRManagementDB].[dbo].[ChangeRequest] AS cr ON App.CRID = cr.CRID
                LEFT JOIN [CRManagementDB].[dbo].[ChangeType] AS ct ON ct.ChangeTypeID = cr.ChangeTypeID
                LEFT JOIN [CRManagementDB].[dbo].[Priority] AS p ON p.PriorityID = cr.PriorityID
                LEFT JOIN [CRManagementDB].[dbo].[Division] AS d ON d.DivisionID = cr.DivisionID
                LEFT JOIN [CRManagementDB].[dbo].[Module] AS m ON m.ModuleID = cr.ModuleID
                LEFT JOIN [CRManagementDB].[dbo].[CRStatus] AS s ON s.StatusID = cr.StatusID
                WHERE cr.Active = 1
                    AND cr.StatusID = @StatusID
                    AND (App.IsApproved = 0)
                    AND (App.AssignedTo = @EmpNo OR App.AssignedBy = @EmpNo OR cr.RequesterUserName = @EmpNo)
                ORDER BY
                    cr.CRID DESC;";

            var changeRequests = _connectionService.Query<ChangeRequest>(
                sql,
                new
                {
                    EmpNo = empNo,
                    StatusID = rejectedStatusId
                }).ToList();

            if (!changeRequests.Any())
                return changeRequests;

            // 3. Resolve Full Names for Requesters and Approvers
            var userNames = changeRequests
                .SelectMany(cr => new[] { cr.RequestedBy, cr.ApproverUserName })
                .Where(u => !string.IsNullOrWhiteSpace(u))
                .Distinct()
                .ToList();

            if (userNames.Any())
            {
                const string usersQuery = @"
                    SELECT UserName, FirstName, LastName
                    FROM Users
                    WHERE UserName IN @UserNames";

                var userParams = new DynamicParameters();
                userParams.Add("@UserNames", userNames);

                var usersTable = _connectionService.ReturnWithPara2(usersQuery, userParams);

                var nameLookup = usersTable.AsEnumerable()
                    .ToDictionary(
                        r => r.Field<string>("UserName"),
                        r =>
                        {
                            var uName = r.Field<string>("UserName");
                            var fullName = $"{r.Field<string?>("FirstName")} {r.Field<string?>("LastName")}".Trim();
                            return string.IsNullOrWhiteSpace(fullName) ? uName : $"{uName} - {fullName}";
                        },
                        StringComparer.OrdinalIgnoreCase);

                foreach (var cr in changeRequests)
                {
                    if (!string.IsNullOrWhiteSpace(cr.RequestedBy) &&
                        nameLookup.TryGetValue(cr.RequestedBy, out var requesterFormattedName))
                    {
                        cr.RequestedBy = requesterFormattedName;
                    }

                    if (!string.IsNullOrWhiteSpace(cr.ApproverUserName) &&
                        nameLookup.TryGetValue(cr.ApproverUserName, out var approverFormattedName))
                    {
                        cr.ApproverUserName = approverFormattedName;
                    }
                }
            }

            return changeRequests;
        }
        public async Task<IEnumerable<ChangeRequest>> GetAllChangeRequestsTestingAssignAsync(string empNo)
        {
            const string getDeptHeadStepSql = @"
                SELECT TOP 1 StepID 
                FROM [CRManagementDB].[dbo].[WorkflowStep] 
                WHERE StepName = 'Division Head Approval' AND Active = 1
                ORDER BY StepOrder ASC";

            var stepIdObj = _connectionService.ExecuteScalar(getDeptHeadStepSql);

            if (stepIdObj == null || stepIdObj == DBNull.Value)
            {
                throw new InvalidOperationException("Workflow step 'Division Head Approval' was not found or is inactive.");
            }

            int deptHeadStepId = Convert.ToInt32(stepIdObj);

            // Get all StatusIDs NOT in the excluded set (Draft, Submitted, Approved, Assessment)
            const string getTestingStatusIdsSql = @"
                SELECT StatusID 
                FROM [CRManagementDB].[dbo].[CRStatus] 
                WHERE StatusName != 'Draft'
                  AND StatusName != 'Submitted'
                  AND StatusName != 'Approved'
                  AND StatusName != 'Assessment'
                  AND Active = 1";

            var statusTable = _connectionService.ReturnWithPara(getTestingStatusIdsSql, null);
            var statusIds = statusTable.AsEnumerable()
                .Select(r => r.Field<int>("StatusID"))
                .ToList();

            if (!statusIds.Any())
            {
                return Enumerable.Empty<ChangeRequest>();
            }

            const string sql = @"
                SELECT
                    cr.CRID,
                    cr.CRNumber,
                    cr.ChangeTitle,
                    cr.Summary,
                    cr.ProposalNumber,
                    ct.ChangeTypeName AS ChangeType,
                    p.PriorityName AS Priority,
                    cr.DivisionID,
                    d.DivisionName AS Division,
                    cr.ModuleID,
                    cr.ActivitiesTasks,
                    cr.FixedAssets,
                    cr.RiskAssessment,
                    m.ModuleName AS Module,
                    s.StatusName AS Status,
                    cr.RequesterUserName AS RequestedBy,
                    App.AssignedTo AS ApproverUserName,
                    cr.RequestedDate,
                    v.VendorName AS Vendor,
                    ci.ImpactName AS ChangeImpact
                FROM [dbo].[Approval] AS App
                INNER JOIN [CRManagementDB].[dbo].[ChangeRequest] AS cr ON App.CRID = cr.CRID
                LEFT JOIN [CRManagementDB].[dbo].[ChangeType] AS ct ON ct.ChangeTypeID = cr.ChangeTypeID
                LEFT JOIN [CRManagementDB].[dbo].[Priority] AS p ON p.PriorityID = cr.PriorityID
                LEFT JOIN [CRManagementDB].[dbo].[Division] AS d ON d.DivisionID = cr.DivisionID
                LEFT JOIN [CRManagementDB].[dbo].[Module] AS m ON m.ModuleID = cr.ModuleID
                LEFT JOIN [CRManagementDB].[dbo].[CRStatus] AS s ON s.StatusID = cr.StatusID
                LEFT JOIN [CRManagementDB].[dbo].[Vendor] AS v ON v.VendorID = cr.VendorID 
                LEFT JOIN [CRManagementDB].[dbo].[ChangeImpact] AS ci ON ci.ImpactID = cr.ImpactID
                WHERE cr.Active = 1
                    AND App.Active = 1
                    AND App.IsApproved = 1
                    AND App.StepID = @StepID
                    AND App.AssignedTo = @EmpNo
                    AND cr.StatusID IN @StatusIDs
                ORDER BY
                    cr.CRID DESC;";

            var changeRequests = _connectionService.Query<ChangeRequest>(
                sql,
                new
                {
                    EmpNo = empNo,
                    StepID = deptHeadStepId,
                    StatusIDs = statusIds
                }).ToList();

            if (!changeRequests.Any())
                return changeRequests;

            // 4. Resolve Full Names for Requesters and Approvers
            var userNames = changeRequests
                .SelectMany(cr => new[] { cr.RequestedBy, cr.ApproverUserName })
                .Where(u => !string.IsNullOrWhiteSpace(u))
                .Distinct()
                .ToList();

            if (userNames.Any())
            {
                const string usersQuery = @"
                    SELECT UserName, FirstName, LastName
                    FROM Users
                    WHERE UserName IN @UserNames";

                var userParams = new DynamicParameters();
                userParams.Add("@UserNames", userNames);

                var usersTable = _connectionService.ReturnWithPara2(usersQuery, userParams);

                var nameLookup = usersTable.AsEnumerable()
                    .ToDictionary(
                        r => r.Field<string>("UserName"),
                        r =>
                        {
                            var uName = r.Field<string>("UserName");
                            var fullName = $"{r.Field<string?>("FirstName")} {r.Field<string?>("LastName")}".Trim();
                            return string.IsNullOrWhiteSpace(fullName) ? uName : $"{uName} - {fullName}";
                        },
                        StringComparer.OrdinalIgnoreCase);

                foreach (var cr in changeRequests)
                {
                    if (!string.IsNullOrWhiteSpace(cr.RequestedBy) &&
                        nameLookup.TryGetValue(cr.RequestedBy, out var requesterFormattedName))
                    {
                        cr.RequestedBy = requesterFormattedName;
                    }

                    if (!string.IsNullOrWhiteSpace(cr.ApproverUserName) &&
                        nameLookup.TryGetValue(cr.ApproverUserName, out var approverFormattedName))
                    {
                        cr.ApproverUserName = approverFormattedName;
                    }
                }
            }

            var crIds = changeRequests.Select(cr => cr.CRID).Distinct().ToList();

            const string attachmentsQuery = @"
                SELECT AttachmentID, CRID, FileName, FilePath, UploadedBy, UploadedDate, Active
                FROM [CRManagementDB].[dbo].[Attachment]
                WHERE CRID IN @CRIDs AND Active = 1
                ORDER BY UploadedDate DESC";

            var attachmentParams = new DynamicParameters();
            attachmentParams.Add("@CRIDs", crIds);

            var attachmentsTable = _connectionService.ReturnWithPara(attachmentsQuery, attachmentParams);

            var attachmentsByCrId = attachmentsTable.AsEnumerable()
                .GroupBy(r => r.Field<int>("CRID"))
                .ToDictionary(
                    g => g.Key,
                    g => g.Select(r => new Attachment
                    {
                        AttachmentID = r.Field<int>("AttachmentID"),
                        CRID = r.Field<int>("CRID"),
                        FileName = r.Field<string>("FileName"),
                        FilePath = r.Field<string>("FilePath"),
                        UploadedBy = r.Field<string>("UploadedBy"),
                        UploadedDate = r.Field<DateTime>("UploadedDate"),
                        Active = r.Field<bool>("Active")
                    }).ToList()
                );

            foreach (var cr in changeRequests)
            {
                cr.Attachments = attachmentsByCrId.TryGetValue(cr.CRID, out var files)
                    ? files
                    : new List<Attachment>();
            }

            return changeRequests;
        }

        public async Task<IEnumerable<ChangeRequest>> GetAllChangeRequestsFinalApprovalsAsync(string empNo)
        {
            const string getDeptHeadStepSql = @"
                SELECT TOP 1 StepID 
                FROM [CRManagementDB].[dbo].[WorkflowStep] 
                WHERE StepName = 'Final Approval' AND Active = 1
                ORDER BY StepOrder ASC";

            var stepIdObj = _connectionService.ExecuteScalar(getDeptHeadStepSql);

            if (stepIdObj == null || stepIdObj == DBNull.Value)
            {
                throw new InvalidOperationException("Workflow step 'Final Approval' was not found or is inactive.");
            }

            int deptHeadStepId = Convert.ToInt32(stepIdObj);

            // Get all StatusIDs NOT in the excluded set (Draft, Submitted, Approved, Assessment)
            const string getTestingStatusIdsSql = @"
                SELECT StatusID 
                FROM [CRManagementDB].[dbo].[CRStatus] 
                WHERE StatusName = 'TestingApproved'
                  AND Active = 1";

            var statusTable = _connectionService.ReturnWithPara(getTestingStatusIdsSql, null);
            var statusIds = statusTable.AsEnumerable()
                .Select(r => r.Field<int>("StatusID"))
                .ToList();

            if (!statusIds.Any())
            {
                return Enumerable.Empty<ChangeRequest>();
            }

            const string sql = @"
                SELECT
                    cr.CRID,
                    cr.CRNumber,
                    cr.ChangeTitle,
                    cr.Summary,
                    cr.ProposalNumber,
                    ct.ChangeTypeName AS ChangeType,
                    p.PriorityName AS Priority,
                    cr.DivisionID,
                    d.DivisionName AS Division,
                    cr.ModuleID,
                    cr.ActivitiesTasks,
                    cr.FixedAssets,
                    cr.RiskAssessment,
                    m.ModuleName AS Module,
                    s.StatusName AS Status,
                    cr.RequesterUserName AS RequestedBy,
                    App.AssignedTo AS ApproverUserName,
                    cr.RequestedDate,
                    v.VendorName AS Vendor,
                    ci.ImpactName AS ChangeImpact
                FROM [dbo].[Approval] AS App
                INNER JOIN [CRManagementDB].[dbo].[ChangeRequest] AS cr ON App.CRID = cr.CRID
                LEFT JOIN [CRManagementDB].[dbo].[ChangeType] AS ct ON ct.ChangeTypeID = cr.ChangeTypeID
                LEFT JOIN [CRManagementDB].[dbo].[Priority] AS p ON p.PriorityID = cr.PriorityID
                LEFT JOIN [CRManagementDB].[dbo].[Division] AS d ON d.DivisionID = cr.DivisionID
                LEFT JOIN [CRManagementDB].[dbo].[Module] AS m ON m.ModuleID = cr.ModuleID
                LEFT JOIN [CRManagementDB].[dbo].[CRStatus] AS s ON s.StatusID = cr.StatusID
                LEFT JOIN [CRManagementDB].[dbo].[Vendor] AS v ON v.VendorID = cr.VendorID 
                LEFT JOIN [CRManagementDB].[dbo].[ChangeImpact] AS ci ON ci.ImpactID = cr.ImpactID
                WHERE cr.Active = 1
                    AND App.Active = 1
                    AND App.StepID = @StepID
                    AND App.AssignedTo = @EmpNo
                    AND cr.StatusID IN @StatusIDs
                ORDER BY
                    cr.CRID DESC;";

            var changeRequests = _connectionService.Query<ChangeRequest>(
                sql,
                new
                {
                    EmpNo = empNo,
                    StepID = deptHeadStepId,
                    StatusIDs = statusIds
                }).ToList();

            if (!changeRequests.Any())
                return changeRequests;

            // 4. Resolve Full Names for Requesters and Approvers
            var userNames = changeRequests
                .SelectMany(cr => new[] { cr.RequestedBy, cr.ApproverUserName })
                .Where(u => !string.IsNullOrWhiteSpace(u))
                .Distinct()
                .ToList();

            if (userNames.Any())
            {
                const string usersQuery = @"
                    SELECT UserName, FirstName, LastName
                    FROM Users
                    WHERE UserName IN @UserNames";

                var userParams = new DynamicParameters();
                userParams.Add("@UserNames", userNames);

                var usersTable = _connectionService.ReturnWithPara2(usersQuery, userParams);

                var nameLookup = usersTable.AsEnumerable()
                    .ToDictionary(
                        r => r.Field<string>("UserName"),
                        r =>
                        {
                            var uName = r.Field<string>("UserName");
                            var fullName = $"{r.Field<string?>("FirstName")} {r.Field<string?>("LastName")}".Trim();
                            return string.IsNullOrWhiteSpace(fullName) ? uName : $"{uName} - {fullName}";
                        },
                        StringComparer.OrdinalIgnoreCase);

                foreach (var cr in changeRequests)
                {
                    if (!string.IsNullOrWhiteSpace(cr.RequestedBy) &&
                        nameLookup.TryGetValue(cr.RequestedBy, out var requesterFormattedName))
                    {
                        cr.RequestedBy = requesterFormattedName;
                    }

                    if (!string.IsNullOrWhiteSpace(cr.ApproverUserName) &&
                        nameLookup.TryGetValue(cr.ApproverUserName, out var approverFormattedName))
                    {
                        cr.ApproverUserName = approverFormattedName;
                    }
                }
            }

            var crIds = changeRequests.Select(cr => cr.CRID).Distinct().ToList();

            const string attachmentsQuery = @"
                SELECT AttachmentID, CRID, FileName, FilePath, UploadedBy, UploadedDate, Active
                FROM [CRManagementDB].[dbo].[Attachment]
                WHERE CRID IN @CRIDs AND Active = 1
                ORDER BY UploadedDate DESC";

            var attachmentParams = new DynamicParameters();
            attachmentParams.Add("@CRIDs", crIds);

            var attachmentsTable = _connectionService.ReturnWithPara(attachmentsQuery, attachmentParams);

            var attachmentsByCrId = attachmentsTable.AsEnumerable()
                .GroupBy(r => r.Field<int>("CRID"))
                .ToDictionary(
                    g => g.Key,
                    g => g.Select(r => new Attachment
                    {
                        AttachmentID = r.Field<int>("AttachmentID"),
                        CRID = r.Field<int>("CRID"),
                        FileName = r.Field<string>("FileName"),
                        FilePath = r.Field<string>("FilePath"),
                        UploadedBy = r.Field<string>("UploadedBy"),
                        UploadedDate = r.Field<DateTime>("UploadedDate"),
                        Active = r.Field<bool>("Active")
                    }).ToList()
                );

            foreach (var cr in changeRequests)
            {
                cr.Attachments = attachmentsByCrId.TryGetValue(cr.CRID, out var files)
                    ? files
                    : new List<Attachment>();
            }

            return changeRequests;
        }





        public async Task<bool> RejectChangeRequestAsync(
            int crId,
            string rejectReason,
            string rejectedByEmpId)
        {
            if (crId <= 0)
                throw new ArgumentException("Invalid Change Request.");

            if (string.IsNullOrWhiteSpace(rejectReason))
                throw new ArgumentException("Please provide a reason for rejection.");

            if (string.IsNullOrWhiteSpace(rejectedByEmpId))
                throw new ArgumentException("Rejected by employee number is required.");

            rejectedByEmpId = rejectedByEmpId.Trim();
            rejectReason = rejectReason.Trim();

            var relatedAuditBefore = CaptureRelatedAuditSnapshot(crId);

            const string sql = @"
                SET NOCOUNT ON;

                DECLARE @RejectedStatusID INT = (
                    SELECT TOP 1 StatusID
                    FROM [CRManagementDB].[dbo].[CRStatus]
                    WHERE StatusName = 'Rejected'
                      AND Active = 1
                );

                IF @RejectedStatusID IS NULL
                BEGIN
                    SELECT CAST(0 AS BIT);
                    RETURN;
                END;

                BEGIN TRY
                    BEGIN TRANSACTION;

                    UPDATE A
                    SET A.ApprovalDate = @ApprovalDate,
                        A.IsApproved = 0,
                        A.Comments = @Comments
                    FROM [CRManagementDB].[dbo].[Approval] A
                    WHERE A.CRID = @CRID
                      AND A.Active = 1;

                    IF @@ROWCOUNT = 0
                    BEGIN
                        ROLLBACK TRANSACTION;
                        SELECT CAST(0 AS BIT);
                        RETURN;
                    END;

                    UPDATE CR
                    SET CR.StatusID = @RejectedStatusID
                    FROM [CRManagementDB].[dbo].[ChangeRequest] CR
                    WHERE CR.CRID = @CRID
                      AND CR.Active = 1;

                    IF @@ROWCOUNT = 0
                    BEGIN
                        ROLLBACK TRANSACTION;
                        SELECT CAST(0 AS BIT);
                        RETURN;
                    END;

                    COMMIT TRANSACTION;

                    SELECT CAST(1 AS BIT);
                END TRY
                BEGIN CATCH
                    IF @@TRANCOUNT > 0
                        ROLLBACK TRANSACTION;

                    THROW;
                END CATCH;";

            var parameters = new DynamicParameters();
            parameters.Add("@ApprovalDate", DateTime.Now);
            parameters.Add("@Comments", rejectReason);
            parameters.Add("@CRID", crId);

            var result = _connectionService.ExecuteScalar(sql, parameters);

            bool rejectionResult =
                result != null &&
                result != DBNull.Value &&
                Convert.ToBoolean(result);

            if (!rejectionResult)
                return false;

            // Write audit after successful database operation.
            WriteRelatedTableAuditChanges(
                relatedAuditBefore,
                crId,
                rejectedByEmpId,
                "Reject"
            );

            var cr = GetChangeRequest(crId);

            if (cr == null)
                throw new Exception("Change Request details could not be retrieved.");

            // Clean employee IDs.
            static string CleanEmployeeId(string value)
            {
                value = (value ?? string.Empty).Trim();

                int slashIndex = value.LastIndexOf('\\');

                if (slashIndex >= 0)
                    value = value.Substring(slashIndex + 1);

                int separatorIndex = value.IndexOf(
                    " - ",
                    StringComparison.Ordinal
                );

                if (separatorIndex >= 0)
                    value = value.Substring(0, separatorIndex);

                return value.Trim();
            }

            // Get StepOrder 1 AssignedTo and AssignedBy users.
            const string getStep1UsersSql = @"
                SELECT TOP 1
                    A.AssignedTo,
                    A.AssignedBy
                FROM [CRManagementDB].[dbo].[Approval] A
                INNER JOIN [CRManagementDB].[dbo].[WorkflowStep] WS
                    ON A.StepID = WS.StepID
                INNER JOIN [CRManagementDB].[dbo].[Workflow] W
                    ON WS.WorkflowID = W.WorkflowID
                WHERE A.CRID = @CRID
                  AND WS.StepOrder = 1
                  AND W.WorkflowName = 'Development CR Workflow'
                  AND A.Active = 1
                ORDER BY A.ApprovalID ASC;";

            var step1Parameters = new DynamicParameters();
            step1Parameters.Add("@CRID", crId);

            var step1UsersTable = _connectionService.ReturnWithPara(
                getStep1UsersSql,
                step1Parameters
            );

            if (step1UsersTable == null || step1UsersTable.Rows.Count == 0)
                throw new Exception("StepOrder 1 approval users could not be found.");

            var step1Row = step1UsersTable.Rows[0];

            string requestedUserEmpId = CleanEmployeeId(
                step1Row["AssignedTo"]?.ToString() ?? string.Empty
            );

            string assignToUserEmpId = CleanEmployeeId(
                step1Row["AssignedBy"]?.ToString() ?? string.Empty
            );

            if (string.IsNullOrWhiteSpace(requestedUserEmpId))
                throw new Exception("StepOrder 1 AssignedTo user could not be identified.");

            if (string.IsNullOrWhiteSpace(assignToUserEmpId))
                throw new Exception("StepOrder 1 AssignedBy user could not be identified.");

            var requestedUser = GetUser(requestedUserEmpId);
            var assignToUser = GetUser(assignToUserEmpId);

            if (requestedUser == null)
                throw new Exception("Requested user details could not be found.");

            if (assignToUser == null)
                throw new Exception("Assigned user details could not be found.");

            if (string.IsNullOrWhiteSpace(assignToUser.Email))
                throw new Exception("Assigned user email address could not be found.");

            // Set email model values.
            cr.RequestedBy = requestedUser.FullName;
            cr.ApproverUserName = assignToUser.FullName;

            List<string> ccEmails = new List<string>
            {
                "dilushac@vallibelfinance.com",
                "nipunish@vallibelfinance.com"
            };

            var emailRequest = new EmailRequest
            {
                To = assignToUser.Email,
                Subject = "Change Request | Division Head Rejection Notification",
                TemplateName = "DivisionHeadRejection",
                ccEmailsModel = ccEmails,
                Model = crId,
                CrModel = cr
            };

            await _emailService.SendAsync(emailRequest);
            //InsertEmailNotification(
            //    crId, assignToUserEmpId, GetStepIdByOrder(1),
            //    assignToUser.Email, "DivisionHeadRejection");

            return true;
        }


        public async Task<bool> SubmitChangeRequestAsync(int crId, string submittedByEmpId)
        {
            var relatedAuditBefore = CaptureRelatedAuditSnapshot(crId);
            if (crId <= 0)
                throw new ArgumentException("Invalid Change Request.");

            const int submittedStatusId = 2;
            const int maxAttempts = 5;

            for (int attempt = 1; attempt <= maxAttempts; attempt++)
            {
                var newCrNumber = GenerateNextCrNumber();

                const string updateSql = @"
                UPDATE ChangeRequest
                SET CRNumber = @CRNumber,
                    StatusID = @StatusID
                WHERE CRID = @CRID
                  AND CRNumber LIKE 'Waiting-%'";

                var parameters = new DynamicParameters();
                parameters.Add("@CRNumber", newCrNumber);
                parameters.Add("@StatusID", submittedStatusId);
                parameters.Add("@CRID", crId);

                try
                {
                    int rowsAffected = _connectionService.ExecuteWithPara(updateSql, parameters);
                    WriteRelatedTableAuditChanges(relatedAuditBefore, crId, submittedByEmpId, "Submit");
                    return rowsAffected > 0;
                }
                catch (Exception ex) when (attempt < maxAttempts && IsDuplicateCrNumberError(ex))
                {
                    continue;
                }
            }

            WriteRelatedTableAuditChanges(relatedAuditBefore, crId, submittedByEmpId, "Submit");
            return false;
        }

        public async Task<bool> DeleteChangeRequestAsync(int crId, string requestedByEmpId)
        {
            var relatedAuditBefore = CaptureRelatedAuditSnapshot(crId);
            if (crId <= 0)
                throw new ArgumentException("Invalid Change Request.");

            const string deactivateApprovalsSql = @"
                UPDATE Approval
                SET Active = 0
                WHERE CRID = @CRID";

            const string deactivateCrSql = @"
                UPDATE ChangeRequest
                SET Active = 0
                WHERE CRID = @CRID
                  AND CRNumber LIKE 'Waiting-%'";

            var parameters = new DynamicParameters();
            parameters.Add("@CRID", crId);

            _connectionService.ExecuteWithPara(deactivateApprovalsSql, parameters);
            int rowsAffected = _connectionService.ExecuteWithPara(deactivateCrSql, parameters);

            WriteRelatedTableAuditChanges(relatedAuditBefore, crId, requestedByEmpId, "Delete");
            return rowsAffected > 0;
        }


        public async Task<bool> CreateAssessmentAsync(int crId, IFormCollection collection, string userName, string empId)
        {
            var relatedAuditBefore = CaptureRelatedAuditSnapshot(crId);
            if (crId <= 0)
                throw new ArgumentException("Invalid Change Request.");

            var activitiesTasks = collection["ActivitiesTasks"].ToString();
            if (string.IsNullOrWhiteSpace(activitiesTasks))
            {
                throw new ArgumentException("Please fill out Activities & Tasks.");
            }

            var fixedAssetInfo = collection["FixedAssetInfo"].ToString();
            if (string.IsNullOrWhiteSpace(fixedAssetInfo))
            {
                throw new ArgumentException("Please fill out Fixed Asset Info.");
            }

            var estimationDaysStr = collection["EffortEstimateDays"].ToString();

            double.TryParse(estimationDaysStr, out double estimationDays);
            DateTime targetDate = DateTime.Now.AddDays(estimationDays);

            var vendorID = collection["VendorID"].ToString();
            var proposalNumber = collection["ProposalNumber"].ToString();

            // "1" = Save as Draft
            // "2" = Submit
            var statusValue = collection["Status"].ToString();
            bool isSubmit = statusValue == "2";

            var targetStatusName = isSubmit
                ? "Assessment"
                : "AssessmentDraft";

            const string updateCrSql = @"
                UPDATE [CRManagementDB].[dbo].[ChangeRequest]
                SET 
                    ActivitiesTasks = @ActivitiesTasks,
                    FixedAssets = @FixedAssets,
                    DueDate = @DueDate,
                    VendorID = @VendorID,
                    ProposalNumber = @ProposalNumber,
                    StatusID = (
                        SELECT TOP 1 StatusID
                        FROM [CRManagementDB].[dbo].[CRStatus]
                        WHERE StatusName = @TargetStatusName
                          AND Active = 1
                    )
                WHERE CRID = @CRID
                  AND Active = 1";

            var crParameters = new DynamicParameters();

            crParameters.Add("@ActivitiesTasks", activitiesTasks);
            crParameters.Add("@FixedAssets", fixedAssetInfo);
            crParameters.Add("@DueDate", targetDate);

            if (string.IsNullOrWhiteSpace(vendorID))
                crParameters.Add("@VendorID", null);
            else
                crParameters.Add("@VendorID", vendorID);

            crParameters.Add("@ProposalNumber", proposalNumber);
            crParameters.Add("@TargetStatusName", targetStatusName);
            crParameters.Add("@CRID", crId);

            int assessmentRowsAffected = _connectionService.ExecuteWithPara(updateCrSql, crParameters);

            // ---------------------------------------------------------
            // Save SRS Attachments
            // ---------------------------------------------------------
            await SaveAttachmentGroupAsync(
                crId,
                collection,
                "srsFile",
                "SRS",
                userName);


            // ---------------------------------------------------------
            // Save BA Attachments
            // ---------------------------------------------------------
            await SaveAttachmentGroupAsync(
                crId,
                collection,
                "baFile",
                "BA",
                userName);


            // ---------------------------------------------------------
            // Save Vendor Attachments
            // ---------------------------------------------------------
            await SaveAttachmentGroupAsync(
                crId,
                collection,
                "vendorFiles",
                "Vendor Report",
                userName);


            // ---------------------------------------------------------
            // On Submit only:
            // Create Development/Security workflow approval
            // ---------------------------------------------------------
            if (isSubmit)
            {
                await InsertDevelopmentApprovalStepAsync(
                    crId,
                    empId);
            }

            WriteRelatedTableAuditChanges(relatedAuditBefore, crId, empId, "CreateAssessment");

            // Send email only when Assessment is submitted
            if (isSubmit)
            {
                var cr = GetChangeRequest(crId);

                if (cr == null)
                {
                    Console.WriteLine(
                        $"[Assessment] Change Request not found: {crId}");
                    return false;
                }

                // RequestedBy = Assessment created/submitted user
                var requestedUser = GetUser(empId);

                // ApproverUserName = StepOrder 1 AssignedTo user
                const string getStep1AssignedToSql = @"
                    SELECT TOP (1)
                        A.AssignedTo
                    FROM Approval A
                    INNER JOIN WorkflowStep WS
                        ON WS.StepID = A.StepID
                    INNER JOIN Workflow W
                        ON W.WorkflowID = WS.WorkflowID
                    WHERE A.CRID = @CRID
                      AND WS.StepOrder = 1
                      AND WS.Active = 1
                      AND W.WorkflowName = 'Development CR Workflow'
                      AND W.Active = 1
                      AND A.Active = 1
                    ORDER BY A.ApprovalID DESC;";

                var step1Parameters = new DynamicParameters();
                step1Parameters.Add("@CRID", crId);

                var step1AssignedToObj =
                    _connectionService.ExecuteScalar(
                        getStep1AssignedToSql,
                        step1Parameters);

                if (step1AssignedToObj == null ||
                    step1AssignedToObj == DBNull.Value)
                {
                    Console.WriteLine(
                        $"[Assessment] StepOrder 1 AssignedTo user not found for CR: {crId}");
                    return false;
                }

                var assignedToUser = GetUser(
                    Convert.ToString(step1AssignedToObj));

                if (requestedUser == null)
                {
                    Console.WriteLine(
                        $"[Assessment] Assessment created user not found: {empId}");
                    return false;
                }

                if (assignedToUser == null)
                {
                    Console.WriteLine(
                        $"[Assessment] StepOrder 1 assigned user not found: {step1AssignedToObj}");
                    return false;
                }

                cr.RequestedBy = requestedUser.FullName;
                cr.ApproverUserName = assignedToUser.FullName;

                // Get Step Order 1 AssignedBy and Step Order 2 AssignedTo
                const string getCcUsersSql = @"
                    SELECT
                        WS.StepOrder,
                        A.AssignedBy,
                        A.AssignedTo
                    FROM Approval A
                    INNER JOIN WorkflowStep WS
                        ON WS.StepID = A.StepID
                    INNER JOIN Workflow W
                        ON W.WorkflowID = WS.WorkflowID
                    WHERE A.CRID = @CRID
                      AND WS.StepOrder IN (1, 2)
                      AND WS.Active = 1
                      AND W.WorkflowName = 'Development CR Workflow'
                      AND W.Active = 1
                      AND A.Active = 1
                    ORDER BY A.ApprovalID DESC;";

                var ccParameters = new DynamicParameters();
                ccParameters.Add("@CRID", crId);

                var ccUsersTable = _connectionService.ReturnWithPara(
                    getCcUsersSql, ccParameters);

                var ccEmployeeIds = new HashSet<string>(
                    StringComparer.OrdinalIgnoreCase);

                if (ccUsersTable != null)
                {
                    foreach (DataRow row in ccUsersTable.Rows)
                    {
                        int stepOrder = Convert.ToInt32(row["StepOrder"]);

                        string assignedBy = row["AssignedBy"]?.ToString()?.Trim();
                        string assignedTo = row["AssignedTo"]?.ToString()?.Trim();

                        // Step Order 1 - AssignedBy
                        if (stepOrder == 1 &&
                            !string.IsNullOrWhiteSpace(assignedBy))
                        {
                            ccEmployeeIds.Add(assignedBy);
                        }

                        // Step Order 2 - AssignedTo
                        if (stepOrder == 2 &&
                            !string.IsNullOrWhiteSpace(assignedTo))
                        {
                            ccEmployeeIds.Add(assignedTo);
                        }
                    }
                }

                List<string> ccEmails = new List<string>
                {
                    "dilushac@vallibelfinance.com",
                    "nipunish@vallibelfinance.com"
                };

                // Resolve employee IDs to email addresses
                foreach (string employeeId in ccEmployeeIds)
                {
                    var ccUser = GetUser(employeeId);

                    if (ccUser != null &&
                        !string.IsNullOrWhiteSpace(ccUser.Email))
                    {
                        ccEmails.Add(ccUser.Email.Trim());
                    }
                }

                // Remove duplicates
                ccEmails = ccEmails
                    .Where(email => !string.IsNullOrWhiteSpace(email))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                var request = new EmailRequest
                {
                    To = assignedToUser.Email,
                    Subject = "CR Management System | Division Head Developer Documentation Approval - Notification",
                    TemplateName = "DivisionHeadDevDocsApproval",
                    ccEmailsModel = ccEmails,
                    Model = crId,
                    CrModel = cr
                };

                await _emailService.SendAsync(request);
                //InsertEmailNotification(
                //    crId, Convert.ToString(step1AssignedToObj),
                //    GetStepIdByOrder(1), assignedToUser.Email,
                //    "DivisionHeadDevDocsApproval");
            }

            return assessmentRowsAffected > 0;
        }

        private async Task SaveAttachmentGroupAsync(
            int crId,
            IFormCollection collection,
            string fieldName,
            string attachmentTypeName,
            string uploadedBy)
        {
            var files = collection.Files
                .Where(f =>
                    f.Name.Equals(fieldName, StringComparison.OrdinalIgnoreCase) &&
                    f.Length > 0)
                .ToList();

            if (files.Count == 0)
                return;

            int attachmentTypeId = GetAttachmentTypeId(attachmentTypeName);

            await SaveAttachmentsAsync(
                crId,
                files,
                attachmentTypeId,
                uploadedBy);
        }

        private int GetAttachmentTypeId(string attachmentTypeName)
        {
            const string sql = @"
                SELECT TOP 1 AttachmentTypeID
                FROM [CRManagementDB].[dbo].[AttachmentType]
                WHERE AttachmentName = @AttachmentName
                  AND Active = 1";

            var parameters = new DynamicParameters();
            parameters.Add("@AttachmentName", attachmentTypeName);

            var table = _connectionService.ReturnWithPara(sql, parameters);

            if (table == null || table.Rows.Count == 0)
            {
                throw new InvalidOperationException(
                    $"Attachment type '{attachmentTypeName}' was not found or is inactive.");
            }

            return table.Rows[0].Field<int>("AttachmentTypeID");
        }
        private async Task InsertDevelopmentApprovalStepAsync(int crId, string empId)
        {
            // ---- 0. Get the WorkflowID of "Development CR Workflow" ----
            const string getWorkflowIdSql = @"
                SELECT TOP (1) WorkflowID
                FROM Workflow
                WHERE WorkflowName = 'Development CR Workflow' AND Active = 1";

            var workflowIdObj = _connectionService.ExecuteScalar(getWorkflowIdSql);
            if (workflowIdObj == null || workflowIdObj == DBNull.Value)
                throw new InvalidOperationException("Workflow 'Development CR Workflow' was not found or is inactive.");

            int workflowId = Convert.ToInt32(workflowIdObj);

            // ---- 1. Get the StepID of StepOrder 2 ("Developer Documentation") ----
            const string getStepIdSql = @"
                SELECT TOP (1) StepID
                FROM WorkflowStep
                WHERE StepOrder = @StepOrder
                  AND WorkflowID = @WorkflowID
                  AND Active = 1";

            var stepParams = new DynamicParameters();
            stepParams.Add("@StepOrder", 2);
            stepParams.Add("@WorkflowID", workflowId);

            var stepTable = _connectionService.ReturnWithPara(getStepIdSql, stepParams);
            if (stepTable == null || stepTable.Rows.Count == 0)
                throw new InvalidOperationException("Workflow step with StepOrder 2 (Developer Documentation) is not configured.");

            var assessmentStepId = stepTable.Rows[0].Field<int>("StepID");

            // ---- 1b. Get the StepID of StepOrder 4 ("Division Head Documentation Approval") ----
            var divisionHeadStepParams = new DynamicParameters();
            divisionHeadStepParams.Add("@StepOrder", 4);
            divisionHeadStepParams.Add("@WorkflowID", workflowId);

            var divisionHeadStepTable = _connectionService.ReturnWithPara(getStepIdSql, divisionHeadStepParams);
            if (divisionHeadStepTable == null || divisionHeadStepTable.Rows.Count == 0)
                throw new InvalidOperationException("Workflow step with StepOrder 4 (Division Head Documentation Approval) is not configured.");

            var divisionHeadStepId = divisionHeadStepTable.Rows[0].Field<int>("StepID");

            // ---- 2. Find who assigned the developer (the approver) ----
            const string getApproverSql = @"
                SELECT TOP (1) AssignedBy
                FROM Approval
                WHERE CRID = @CRID
                  AND StepID = @StepID
                  AND Active = 1
                ORDER BY ApprovalID ASC";

            var approverParams = new DynamicParameters();
            approverParams.Add("@CRID", crId);
            approverParams.Add("@StepID", assessmentStepId);

            var approverTable = _connectionService.ReturnWithPara(getApproverSql, approverParams);
            if (approverTable == null || approverTable.Rows.Count == 0)
                throw new InvalidOperationException(
                    $"No Developer Documentation approval record found for CR {crId}, so the approver could not be determined.");

            var approverUsername = approverTable.Rows[0].Field<string>("AssignedBy");
            if (string.IsNullOrWhiteSpace(approverUsername))
                throw new InvalidOperationException(
                    $"The Developer Documentation approval for CR {crId} has no AssignedBy user.");

            // ---- 3. Close the logged-in user's pending Developer Documentation row ----
            const string findDevRowSql = @"
                SELECT TOP (1) ApprovalID
                FROM Approval
                WHERE CRID = @CRID
                  AND StepID = @StepID
                  AND AssignedTo = @AssignedTo
                  AND Active = 1
                  AND IsApproved IS NULL
                ORDER BY ApprovalID DESC";

            var findParams = new DynamicParameters();
            findParams.Add("@CRID", crId);
            findParams.Add("@StepID", assessmentStepId);
            findParams.Add("@AssignedTo", empId);

            var devRowTable = _connectionService.ReturnWithPara(findDevRowSql, findParams);
            if (devRowTable == null || devRowTable.Rows.Count == 0)
                throw new InvalidOperationException(
                    $"No pending Developer Documentation row found for CR {crId} and user {empId}.");

            var devApprovalId = devRowTable.Rows[0].Field<int>("ApprovalID");

            const string completeDevRowSql = @"
                UPDATE Approval
                SET IsApproved   = 1,
                    ApprovalDate = @ApprovalDate
                WHERE ApprovalID = @ApprovalID";

            var completeParams = new DynamicParameters();
            completeParams.Add("@ApprovalDate", DateTime.Now);
            completeParams.Add("@ApprovalID", devApprovalId);

            await Task.Run(() => _connectionService.ExecuteWithPara(completeDevRowSql, completeParams));

            // ---- 4. Don't insert a second pending row if one already exists for the approver on Division Head Documentation Approval ----
            const string existsSql = @"
                SELECT TOP (1) ApprovalID
                FROM Approval
                WHERE CRID = @CRID
                  AND StepID = @StepID
                  AND AssignedTo = @AssignedTo
                  AND Active = 1
                  AND IsApproved IS NULL";

            var existsParams = new DynamicParameters();
            existsParams.Add("@CRID", crId);
            existsParams.Add("@StepID", divisionHeadStepId);
            existsParams.Add("@AssignedTo", approverUsername);

            var existsTable = _connectionService.ReturnWithPara(existsSql, existsParams);
            if (existsTable != null && existsTable.Rows.Count > 0)
                return;

            // ---- 5. Insert the Division Head Documentation Approval row assigned back to the approver ----
            const string insertApprovalSql = @"
                INSERT INTO Approval
                    (CRID, StepID, AssignedBy, AssignedTo, AssignedDate, Active)
                VALUES
                    (@CRID, @StepID, @AssignedBy, @AssignedTo, @AssignedDate, @Active)";

            var parameters = new DynamicParameters();
            parameters.Add("@CRID", crId);
            parameters.Add("@StepID", divisionHeadStepId);
            parameters.Add("@AssignedBy", empId);
            parameters.Add("@AssignedTo", approverUsername);
            parameters.Add("@AssignedDate", DateTime.Now);
            parameters.Add("@Active", true);

            await Task.Run(() => _connectionService.ExecuteWithPara(insertApprovalSql, parameters));
        }
        private async Task SaveAttachmentsAsync(
            int crId,
            List<IFormFile> files,
            int attachmentTypeId,
            string uploadedBy)
        {
            if (string.IsNullOrWhiteSpace(uploadedBy))
            {
                throw new ArgumentException(
                    "Session expired. Please log in again before uploading attachments.");
            }

            if (attachmentTypeId <= 0)
            {
                throw new ArgumentException("Invalid attachment type.");
            }

            if (files == null || files.Count == 0)
            {
                return;
            }

            var rootPath = Path.Combine(
                _attachmentRootFolder,
                crId.ToString());

            if (!Directory.Exists(rootPath))
            {
                Directory.CreateDirectory(rootPath);
            }

            // IMPORTANT:
            // AttachmentTypeID was missing from your previous INSERT.
            const string insertAttachmentSql = @"
                INSERT INTO [CRManagementDB].[dbo].[Attachment]
                (
                    CRID,
                    AttachmentTypeID,
                    FileName,
                    FilePath,
                    UploadedBy,
                    UploadedDate,
                    Active
                )
                VALUES
                (
                    @CRID,
                    @AttachmentTypeID,
                    @FileName,
                    @FilePath,
                    @UploadedBy,
                    @UploadedDate,
                    @Active
                )";

            foreach (var formFile in files)
            {
                if (formFile == null || formFile.Length == 0)
                    continue;

                var safeFileName =
                    Path.GetFileNameWithoutExtension(formFile.FileName);

                var extension =
                    Path.GetExtension(formFile.FileName);

                var uniqueFileName =
                    $"{safeFileName}_{DateTime.Now:yyyyMMddHHmmssfff}{extension}";

                var fullPath =
                    Path.Combine(rootPath, uniqueFileName);

                // Save physical file
                using (var stream = new FileStream(
                    fullPath,
                    FileMode.Create))
                {
                    await formFile.CopyToAsync(stream);
                }

                // Save database record
                var attachmentParameters = new DynamicParameters();

                attachmentParameters.Add("@CRID", crId);
                attachmentParameters.Add("@AttachmentTypeID", attachmentTypeId);
                attachmentParameters.Add("@FileName", formFile.FileName);
                attachmentParameters.Add("@FilePath", fullPath);
                attachmentParameters.Add("@UploadedBy", uploadedBy);
                attachmentParameters.Add("@UploadedDate", DateTime.Now);
                attachmentParameters.Add("@Active", true);

                _connectionService.ExecuteWithPara(
                    insertAttachmentSql,
                    attachmentParameters);
            }
        }
        public async Task<bool> DeleteAttachmentAsync(int attachmentId, string deletedByEmpId)
        {
            if (attachmentId <= 0)
                throw new ArgumentException("Invalid attachment.");

            // Fetch first so we know the file path to remove from disk.
            var attachment = await GetAttachmentByIdAsync(attachmentId);
            if (attachment == null)
                return false;
            var relatedAuditBefore = CaptureRelatedAuditSnapshot(attachment.CRID);

            const string updateSql = @"
                UPDATE [CRManagementDB].[dbo].[Attachment]
                SET Active = 0,
                    DeletedBy = @DeletedBy
                WHERE AttachmentID = @AttachmentID
                  AND Active = 1";

            var parameters = new DynamicParameters();
            parameters.Add("@AttachmentID", attachmentId);
            parameters.Add("@DeletedBy", deletedByEmpId);

            int rowsAffected = _connectionService.ExecuteWithPara(updateSql, parameters);

            if (rowsAffected <= 0)
                return false;

            try
            {
                if (System.IO.File.Exists(attachment.FilePath))
                {
                    System.IO.File.Delete(attachment.FilePath);
                }
            }
            catch
            {
            }

            WriteRelatedTableAuditChanges(relatedAuditBefore, attachment.CRID, deletedByEmpId, "DeleteAttachment");
            return true;
        }



        public async Task<bool> CreateAssessmentSecurityAsync(
            int crId,
            IFormCollection collection,
            string userName,
            string empId)
        {
            if (crId <= 0)
                throw new ArgumentException("Invalid Change Request.");

            empId = (empId ?? string.Empty).Trim();

            var relatedAuditBefore = CaptureRelatedAuditSnapshot(crId);

            var statusValue = collection["Status"].ToString();
            bool isSubmit = statusValue == "2";

            var targetStatusName = isSubmit ? "SecurityApproved" : "SecurityDraft";

            var riskAssessment = collection["RiskAssessment"].ToString().Trim();
            var securityRequirements = collection["SecurityRequirements"].ToString().Trim();
            var securityRisksIdentified = collection["SecurityRisksIdentified"].ToString().Trim();
            var riskTreatmentControls = collection["RiskTreatmentControls"].ToString().Trim();
            var dependenciesImpact = collection["DependenciesImpact"].ToString().Trim();

            int? changeImpactId = int.TryParse(
                collection["ImpactID"], out var parsedImpactId)
                    ? parsedImpactId
                    : (int?)null;

            if (isSubmit)
            {
                if (string.IsNullOrWhiteSpace(riskAssessment))
                    throw new ArgumentException("Please fill out the Information Security Risk Assessment.");

                if (string.IsNullOrWhiteSpace(securityRequirements))
                    throw new ArgumentException("Please fill out the Security Requirements.");

                if (string.IsNullOrWhiteSpace(securityRisksIdentified))
                    throw new ArgumentException("Please fill out the Security Risks Identified.");

                if (string.IsNullOrWhiteSpace(riskTreatmentControls))
                    throw new ArgumentException("Please fill out the Risk Treatment Controls.");

                if (string.IsNullOrWhiteSpace(dependenciesImpact))
                    throw new ArgumentException("Please fill out the Dependencies Impact.");

                if (changeImpactId == null)
                    throw new ArgumentException("Please select a Change Impact.");

                if (string.IsNullOrWhiteSpace(empId))
                    throw new ArgumentException("Employee number is required.");
            }


            if (!isSubmit)
            {
                const string getStatusIdSql = @"
                    SELECT TOP 1 StatusID
                    FROM [CRManagementDB].[dbo].[CRStatus]
                    WHERE StatusName = @StatusName
                      AND Active = 1";

                var statusIdObj = _connectionService.ExecuteScalar(
                    getStatusIdSql,
                    new { StatusName = targetStatusName });

                if (statusIdObj == null || statusIdObj == DBNull.Value)
                    throw new InvalidOperationException(
                        $"Status '{targetStatusName}' was not found or is inactive.");

                int draftStatusId = Convert.ToInt32(statusIdObj);

                const string updateCrSql = @"
                    UPDATE [CRManagementDB].[dbo].[ChangeRequest]
                    SET RiskAssessment = @RiskAssessment,
                        SecurityRequirements = @SecurityRequirements,
                        SecurityRisksIdentified = @SecurityRisksIdentified,
                        RiskTreatmentControls = @RiskTreatmentControls,
                        DependenciesImpact = @DependenciesImpact,
                        ImpactID = @ImpactID,
                        StatusID = @StatusID
                    WHERE CRID = @CRID
                      AND Active = 1";

                var draftParams = new DynamicParameters();

                draftParams.Add("@RiskAssessment", riskAssessment);
                draftParams.Add("@SecurityRequirements", securityRequirements);
                draftParams.Add("@SecurityRisksIdentified", securityRisksIdentified);
                draftParams.Add("@RiskTreatmentControls", riskTreatmentControls);
                draftParams.Add("@DependenciesImpact", dependenciesImpact);
                draftParams.Add("@ImpactID", changeImpactId, DbType.Int32);
                draftParams.Add("@StatusID", draftStatusId);
                draftParams.Add("@CRID", crId);

                int draftRows = _connectionService.ExecuteWithPara(
                    updateCrSql, draftParams);

                if (draftRows > 0)
                {
                    WriteRelatedTableAuditChanges(
                        relatedAuditBefore,
                        crId,
                        empId,
                        "SaveSecurityAssessmentDraft");
                }

                return draftRows > 0;
            }


            const string sql = @"
                SET NOCOUNT ON;

                DECLARE @WorkflowID INT = (
                    SELECT TOP 1 WorkflowID
                    FROM [CRManagementDB].[dbo].[Workflow]
                    WHERE WorkflowName = 'Development CR Workflow'
                      AND Active = 1
                );

                DECLARE @SecurityStepID INT = (
                    SELECT TOP 1 StepID
                    FROM [CRManagementDB].[dbo].[WorkflowStep]
                    WHERE StepOrder = 5
                      AND WorkflowID = @WorkflowID
                      AND Active = 1
                );

                DECLARE @DivHeadStepID INT = (
                    SELECT TOP 1 StepID
                    FROM [CRManagementDB].[dbo].[WorkflowStep]
                    WHERE StepOrder = 1
                      AND WorkflowID = @WorkflowID
                      AND Active = 1
                );

                DECLARE @DivHeadSecurityStepID INT = (
                    SELECT TOP 1 StepID
                    FROM [CRManagementDB].[dbo].[WorkflowStep]
                    WHERE StepOrder = 6
                      AND WorkflowID = @WorkflowID
                      AND Active = 1
                );

                DECLARE @SecurityApprovedStatusID INT = (
                    SELECT TOP 1 StatusID
                    FROM [CRManagementDB].[dbo].[CRStatus]
                    WHERE StatusName = 'SecurityApproved'
                      AND Active = 1
                );

                IF @WorkflowID IS NULL
                   OR @SecurityStepID IS NULL
                   OR @DivHeadStepID IS NULL
                   OR @DivHeadSecurityStepID IS NULL
                   OR @SecurityApprovedStatusID IS NULL
                BEGIN
                    SELECT CAST(0 AS BIT);
                    RETURN;
                END;

                -- Latest pending Security approval assigned to logged-in user.
                DECLARE @LatestSecurityApprovalID INT = (
                    SELECT TOP 1 ApprovalID
                    FROM [CRManagementDB].[dbo].[Approval]
                    WHERE CRID = @CRID
                      AND StepID = @SecurityStepID
                      AND AssignedTo = @EmpID
                      AND Active = 1
                      AND IsApproved IS NULL
                      AND (Decision IS NULL OR Decision = '' OR Decision = 'Pending')
                    ORDER BY ApprovalID DESC
                );

                IF @LatestSecurityApprovalID IS NULL
                BEGIN
                    SELECT CAST(0 AS BIT);
                    RETURN;
                END;

                -- StepOrder 1: Division Head.
                DECLARE @AssignToUser NVARCHAR(200) = (
                    SELECT TOP 1 A.AssignedTo
                    FROM [CRManagementDB].[dbo].[Approval] A
                    WHERE A.CRID = @CRID
                      AND A.StepID = @DivHeadStepID
                      AND A.Active = 1
                    ORDER BY A.AssignedDate ASC, A.ApprovalID ASC
                );

                -- StepOrder 3: Requested By user.
                DECLARE @RequestedByUser NVARCHAR(200) = (
                    SELECT TOP 1 A.AssignedTo
                    FROM [CRManagementDB].[dbo].[Approval] A
                    INNER JOIN [CRManagementDB].[dbo].[WorkflowStep] WS
                        ON WS.StepID = A.StepID
                    WHERE A.CRID = @CRID
                      AND WS.StepOrder = 3
                      AND WS.WorkflowID = @WorkflowID
                      AND WS.Active = 1
                      AND A.Active = 1
                    ORDER BY A.AssignedDate ASC, A.ApprovalID ASC
                );

                IF @AssignToUser IS NULL OR @RequestedByUser IS NULL
                BEGIN
                    SELECT CAST(0 AS BIT);
                    RETURN;
                END;

                BEGIN TRY

                    BEGIN TRANSACTION;

                    -- Update Security Assessment details.
                    UPDATE [CRManagementDB].[dbo].[ChangeRequest]
                    SET RiskAssessment = @RiskAssessment,
                        SecurityRequirements = @SecurityRequirements,
                        SecurityRisksIdentified = @SecurityRisksIdentified,
                        RiskTreatmentControls = @RiskTreatmentControls,
                        DependenciesImpact = @DependenciesImpact,
                        ImpactID = @ImpactID,
                        StatusID = @SecurityApprovedStatusID
                    WHERE CRID = @CRID
                      AND Active = 1;

                    IF @@ROWCOUNT = 0
                        THROW 50001, 'Change Request could not be updated.', 1;

                    -- Close the current Security approval.
                    UPDATE [CRManagementDB].[dbo].[Approval]
                    SET IsApproved = 1,
                        Decision = 'Approved',
                        ApprovalDate = @Now
                    WHERE ApprovalID = @LatestSecurityApprovalID
                      AND Active = 1;

                    -- Create Division Head Security approval.
                    -- AssignedTo = StepOrder 1 user.
                    INSERT INTO [CRManagementDB].[dbo].[Approval]
                        (CRID, StepID, AssignedBy, AssignedTo,
                         AssignedDate, Active)
                    VALUES
                        (@CRID, @DivHeadSecurityStepID, @EmpID,
                         @AssignToUser, @Now, 1);

                    COMMIT TRANSACTION;

                    SELECT CAST(1 AS BIT);

                END TRY
                BEGIN CATCH

                    IF @@TRANCOUNT > 0
                        ROLLBACK TRANSACTION;

                    THROW;

                END CATCH;
            ";

            var parameters = new DynamicParameters();

            parameters.Add("@CRID", crId);
            parameters.Add("@EmpID", empId);
            parameters.Add("@RiskAssessment", riskAssessment);
            parameters.Add("@SecurityRequirements", securityRequirements);
            parameters.Add("@SecurityRisksIdentified", securityRisksIdentified);
            parameters.Add("@RiskTreatmentControls", riskTreatmentControls);
            parameters.Add("@DependenciesImpact", dependenciesImpact);
            parameters.Add("@ImpactID", changeImpactId, DbType.Int32);
            parameters.Add("@Now", DateTime.Now);

            var success = _connectionService.ExecuteScalar(sql, parameters);

            bool securitySubmitResult =
                success != null &&
                success != DBNull.Value &&
                Convert.ToBoolean(success);

            if (!securitySubmitResult)
                return false;


            WriteRelatedTableAuditChanges(
                relatedAuditBefore,
                crId,
                empId,
                "CreateAssessmentSecurity");


            var cr = GetChangeRequest(crId);

            if (cr == null)
            {
                throw new InvalidOperationException(
                    $"Change Request not found: {crId}");
            }


            const string getAssignedUsersSql = @"
                SELECT
                    WS.StepOrder,
                    A.AssignedTo
                FROM [CRManagementDB].[dbo].[Approval] A
                INNER JOIN [CRManagementDB].[dbo].[WorkflowStep] WS
                    ON WS.StepID = A.StepID
                INNER JOIN [CRManagementDB].[dbo].[Workflow] W
                    ON W.WorkflowID = WS.WorkflowID
                WHERE A.CRID = @CRID
                  AND WS.StepOrder IN (1, 3)
                  AND WS.Active = 1
                  AND W.WorkflowName = 'Development CR Workflow'
                  AND W.Active = 1
                  AND A.Active = 1
                ORDER BY WS.StepOrder, A.AssignedDate ASC, A.ApprovalID ASC;";

            var assignedParams = new DynamicParameters();
            assignedParams.Add("@CRID", crId);

            var assignedTable = _connectionService.ReturnWithPara(
                getAssignedUsersSql,
                assignedParams);

            string assignToUserId = null;
            string requestedByUserId = null;

            if (assignedTable != null)
            {
                foreach (DataRow row in assignedTable.Rows)
                {
                    int stepOrder = Convert.ToInt32(row["StepOrder"]);

                    string assignedTo = row["AssignedTo"]?.ToString();

                    if (stepOrder == 1 &&
                        string.IsNullOrWhiteSpace(assignToUserId))
                    {
                        assignToUserId = assignedTo;
                    }

                    if (stepOrder == 3 &&
                        string.IsNullOrWhiteSpace(requestedByUserId))
                    {
                        requestedByUserId = assignedTo;
                    }
                }
            }

            if (string.IsNullOrWhiteSpace(assignToUserId))
            {
                throw new InvalidOperationException(
                    $"StepOrder 1 AssignedTo user not found for CR: {crId}");
            }

            if (string.IsNullOrWhiteSpace(requestedByUserId))
            {
                throw new InvalidOperationException(
                    $"StepOrder 3 AssignedTo user not found for CR: {crId}");
            }

            var assignToUser = GetUser(assignToUserId);
            var requestedByUser = GetUser(requestedByUserId);

            if (assignToUser == null || requestedByUser == null)
            {
                throw new InvalidOperationException(
                    $"Unable to retrieve assigned user details for CR: {crId}");
            }

            cr.ApproverUserName = assignToUser.FullName;
            cr.RequestedBy = requestedByUser.FullName;


            // Get CC users: Step 1 AssignedBy, Step 1 AssignedTo,
            // Step 2 AssignedTo and Step 5 AssignedTo.
            const string getCcUsersSql = @"
                SELECT
                    WS.StepOrder,
                    A.AssignedBy,
                    A.AssignedTo
                FROM [CRManagementDB].[dbo].[Approval] A
                INNER JOIN [CRManagementDB].[dbo].[WorkflowStep] WS
                    ON WS.StepID = A.StepID
                INNER JOIN [CRManagementDB].[dbo].[Workflow] W
                    ON W.WorkflowID = WS.WorkflowID
                WHERE A.CRID = @CRID
                  AND WS.StepOrder IN (1, 2, 5)
                  AND WS.Active = 1
                  AND W.WorkflowName = 'Development CR Workflow'
                  AND W.Active = 1
                  AND A.Active = 1
                ORDER BY A.ApprovalID DESC;";

            var ccParams = new DynamicParameters();
            ccParams.Add("@CRID", crId);

            var ccUsersTable = _connectionService.ReturnWithPara(
                getCcUsersSql, ccParams);

            var ccEmployeeIds = new HashSet<string>(
                StringComparer.OrdinalIgnoreCase);

            if (ccUsersTable != null)
            {
                foreach (DataRow row in ccUsersTable.Rows)
                {
                    int stepOrder = Convert.ToInt32(row["StepOrder"]);

                    string assignedBy = row["AssignedBy"]?.ToString()?.Trim();
                    string assignedTo = row["AssignedTo"]?.ToString()?.Trim();

                    // Step Order 1 - AssignedBy
                    if (stepOrder == 1 &&
                        !string.IsNullOrWhiteSpace(assignedBy))
                    {
                        ccEmployeeIds.Add(assignedBy);
                    }

                    // Step Order 1 - AssignedTo
                    // Step Order 2 - AssignedTo
                    // Step Order 5 - AssignedTo
                    if ((stepOrder == 1 || stepOrder == 2 || stepOrder == 5) &&
                        !string.IsNullOrWhiteSpace(assignedTo))
                    {
                        ccEmployeeIds.Add(assignedTo);
                    }
                }
            }

            // Prepare CC email list
            List<string> ccEmails = new List<string>
            {
                "dilushac@vallibelfinance.com",
                "nipunish@vallibelfinance.com"
            };

            // Resolve employee IDs to email addresses
            foreach (string employeeId in ccEmployeeIds)
            {
                var ccUser = GetUser(employeeId);

                if (ccUser != null &&
                    !string.IsNullOrWhiteSpace(ccUser.Email))
                {
                    ccEmails.Add(ccUser.Email.Trim());
                }
            }

            // Remove duplicate and empty email addresses
            ccEmails = ccEmails
                .Where(email => !string.IsNullOrWhiteSpace(email))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            var request = new EmailRequest
            {
                To = assignToUser.Email,
                Subject = "CR Management System | Security Review Assigned",
                TemplateName = "DivisionHeadSecurityApproval",
                ccEmailsModel = ccEmails,
                Model = crId,
                CrModel = cr
            };

            await _emailService.SendAsync(request);
            //InsertEmailNotification(
            //    crId, assignToUserId, GetStepIdByOrder(1),
            //    assignToUser.Email, "DivisionHeadSecurityApproval");

            return true;
        }

        public Task<IEnumerable<ChangeRequest>> GetChangeImpactsAsync()
        {
            const string sql = @"
                SELECT ImpactID   AS ImpactID,
                       ImpactName AS ChangeImpactName
                FROM [CRManagementDB].[dbo].[ChangeImpact]
                WHERE Active = 1
                ORDER BY ImpactID";

            var result = _connectionService.Query<ChangeRequest>(sql, new { })
                            ?? Enumerable.Empty<ChangeRequest>();

            return Task.FromResult(result);
        }

        public async Task<bool> RejectAssessmentSecurityAsync(int crId, IFormCollection collection, string userName, string empId)
        {
            if (crId <= 0)
                throw new ArgumentException("Invalid Change Request.");

            var relatedAuditBefore = CaptureRelatedAuditSnapshot(crId);

            var rejectReason = collection["RejectReason"].ToString().Trim();
            if (string.IsNullOrWhiteSpace(rejectReason))
                throw new ArgumentException("Please provide a reason for rejecting this assessment.");

            if (string.IsNullOrWhiteSpace(empId))
                throw new ArgumentException("Employee number is required.");

            empId = empId.Trim();

            const string sql = @"
                SET NOCOUNT ON;

                DECLARE @WorkflowID INT = (
                    SELECT TOP 1 WorkflowID FROM [CRManagementDB].[dbo].[Workflow]
                    WHERE WorkflowName = 'Development CR Workflow' AND Active = 1);

                DECLARE @SecurityStepID INT = (
                    SELECT TOP 1 StepID FROM [CRManagementDB].[dbo].[WorkflowStep]
                    WHERE StepOrder = 5 AND WorkflowID = @WorkflowID AND Active = 1);

                DECLARE @SecurityRollBackStepOrder INT = (
                    SELECT TOP 1 RollBackStepOrder FROM [CRManagementDB].[dbo].[WorkflowStep]
                    WHERE StepID = @SecurityStepID);

                DECLARE @DevDocStepID INT = (
                    SELECT TOP 1 StepID FROM [CRManagementDB].[dbo].[WorkflowStep]
                    WHERE StepOrder = @SecurityRollBackStepOrder AND WorkflowID = @WorkflowID AND Active = 1);

                DECLARE @SecurityRejectedStatusID INT = (
                    SELECT TOP 1 StatusID FROM [CRManagementDB].[dbo].[CRStatus]
                    WHERE StatusName = 'SecurityRejected' AND Active = 1);

                IF @WorkflowID IS NULL OR @SecurityStepID IS NULL OR @SecurityRollBackStepOrder IS NULL
                   OR @DevDocStepID IS NULL OR @SecurityRejectedStatusID IS NULL
                BEGIN
                    SELECT CAST(0 AS BIT) AS Success, NULL AS DevDocAssignedTo, NULL AS RequestedByUser, NULL AS DevDocStepID;
                    RETURN;
                END

                DECLARE @DevDocAssignedTo NVARCHAR(200) = (
                    SELECT TOP 1 AssignedTo FROM [CRManagementDB].[dbo].[Approval]
                    WHERE CRID = @CRID AND StepID = @DevDocStepID AND Active = 1
                    ORDER BY AssignedDate ASC);

                -- StepOrder 3: Requested By user (same lookup pattern as approval flow)
                DECLARE @RequestedByUser NVARCHAR(200) = (
                    SELECT TOP 1 A.AssignedTo
                    FROM [CRManagementDB].[dbo].[Approval] A
                    INNER JOIN [CRManagementDB].[dbo].[WorkflowStep] WS
                        ON WS.StepID = A.StepID
                    WHERE A.CRID = @CRID
                      AND WS.StepOrder = 3
                      AND WS.WorkflowID = @WorkflowID
                      AND WS.Active = 1
                      AND A.Active = 1
                    ORDER BY A.AssignedDate ASC, A.ApprovalID ASC);

                IF @DevDocAssignedTo IS NULL OR @RequestedByUser IS NULL
                BEGIN
                    SELECT CAST(0 AS BIT) AS Success, NULL AS DevDocAssignedTo, NULL AS RequestedByUser, NULL AS DevDocStepID;
                    RETURN;
                END

                BEGIN TRY

                    BEGIN TRANSACTION;

                    UPDATE [CRManagementDB].[dbo].[Approval]
                    SET IsApproved   = 0,
                        ApprovalDate = @Now,
                        Decision     = 'Rejected',
                        Comments     = @RejectReason
                    WHERE CRID = @CRID AND StepID = @SecurityStepID AND Active = 1
                      AND IsApproved IS NULL;

                    IF @@ROWCOUNT = 0
                        THROW 50001, 'Security approval could not be rejected.', 1;

                    INSERT INTO [CRManagementDB].[dbo].[Approval]
                        (CRID, StepID, AssignedBy, AssignedTo, AssignedDate, Active)
                    VALUES
                        (@CRID, @DevDocStepID, @EmpID, @DevDocAssignedTo, @Now, 1);

                    UPDATE [CRManagementDB].[dbo].[ChangeRequest]
                    SET StatusID = @SecurityRejectedStatusID
                    WHERE CRID = @CRID AND Active = 1;

                    COMMIT TRANSACTION;

                    SELECT CAST(1 AS BIT) AS Success, @DevDocAssignedTo AS DevDocAssignedTo,
                           @RequestedByUser AS RequestedByUser, @DevDocStepID AS DevDocStepID;

                END TRY
                BEGIN CATCH

                    IF @@TRANCOUNT > 0
                        ROLLBACK TRANSACTION;

                    THROW;

                END CATCH;";

            var parameters = new DynamicParameters();
            parameters.Add("@CRID", crId);
            parameters.Add("@EmpID", empId);
            parameters.Add("@RejectReason", rejectReason);
            parameters.Add("@Now", DateTime.Now);

            // Use a row-returning call instead of ExecuteScalar, since we now need
            // DevDocAssignedTo / RequestedByUser / DevDocStepID back too.
            var resultTable = _connectionService.ReturnWithPara(sql, parameters);

            if (resultTable == null || resultTable.Rows.Count == 0)
                return false;

            var row = resultTable.Rows[0];

            bool securityRejectResult =
                row["Success"] != DBNull.Value && Convert.ToBoolean(row["Success"]);

            if (!securityRejectResult)
                return false;

            WriteRelatedTableAuditChanges(relatedAuditBefore, crId, empId, "RejectAssessmentSecurity");

            string devDocAssignedTo = row["DevDocAssignedTo"]?.ToString();
            string requestedByUserId = row["RequestedByUser"]?.ToString();
            int devDocStepId = row["DevDocStepID"] == DBNull.Value
                ? 0
                : Convert.ToInt32(row["DevDocStepID"]);

            if (string.IsNullOrWhiteSpace(devDocAssignedTo))
                throw new InvalidOperationException($"Dev Doc AssignedTo user not found for CR: {crId}");

            if (string.IsNullOrWhiteSpace(requestedByUserId))
                throw new InvalidOperationException($"StepOrder 3 AssignedTo user not found for CR: {crId}");

            var cr = GetChangeRequest(crId);

            if (cr == null)
                throw new InvalidOperationException($"Change Request not found: {crId}");

            var assignToUser = GetUser(devDocAssignedTo);
            var requestedByUser = GetUser(requestedByUserId);

            if (assignToUser == null || requestedByUser == null)
                throw new InvalidOperationException($"Unable to retrieve assigned user details for CR: {crId}");

            cr.ApproverUserName = assignToUser.FullName;
            cr.RequestedBy = requestedByUser.FullName;

            List<string> ccEmails = new List<string>
            {
                "dilushac@vallibelfinance.com",
                "nipunish@vallibelfinance.com"
            };

            var request = new EmailRequest
            {
                To = assignToUser.Email,
                Subject = "CR Management System | IS Security Review Rejected",
                TemplateName = "ISOfficerRejection",
                ccEmailsModel = ccEmails,
                Model = crId,
                CrModel = cr
            };

            await _emailService.SendAsync(request);

            //InsertEmailNotification(
            //    crId, devDocAssignedTo, devDocStepId,
            //    assignToUser.Email, "ISOfficerRejection");

            return securityRejectResult;
        }

        public async Task<bool> CreateTestingAsync(
            int crId,
            IFormCollection collection,
            string userName,
            string empId)
        {
            if (crId <= 0)
                throw new ArgumentException("Invalid Change Request.");

            if (string.IsNullOrWhiteSpace(empId))
                throw new ArgumentException("Employee number is required.");

            empId = empId.Trim();

            var statusValue = collection["Status"].ToString();

            bool isPass = statusValue == "2";
            bool isFail = statusValue == "3";

            if (!isPass && !isFail)
                throw new ArgumentException(
                    "Invalid action. Please choose Test Passed or Test Failed.");

            var testResult = collection["Test"].ToString().Trim();

            if (isPass && string.IsNullOrWhiteSpace(testResult))
                throw new ArgumentException(
                    "Please enter the Test Plan and Test Results.");

            var files = collection.Files.GetFiles("TestResultFiles");

            var allowedExt = new[]
            {
                ".pdf", ".doc", ".docx", ".xls", ".xlsx", ".csv", ".txt",
                ".png", ".jpg", ".jpeg", ".gif", ".webp", ".zip"
            };

            const long maxBytes = 10 * 1024 * 1024;

            if (files.Count > 10)
                throw new ArgumentException(
                    "You can upload a maximum of 10 files.");

            foreach (var file in files)
            {
                if (file.Length == 0)
                    continue;

                var ext = Path.GetExtension(file.FileName).ToLowerInvariant();

                if (!allowedExt.Contains(ext))
                    throw new ArgumentException(
                        $"File type not allowed: {file.FileName}");

                if (file.Length > maxBytes)
                    throw new ArgumentException(
                        $"File is larger than 10 MB: {file.FileName}");
            }

            var relatedAuditBefore = CaptureRelatedAuditSnapshot(crId);

            const string passTargetStatusName = "TestingApproved";
            const string failTargetStatusName = "QAReturn";

            const string sql = @"
                SET NOCOUNT ON;

                DECLARE @WorkflowID INT = (
                    SELECT TOP 1 WorkflowID
                    FROM [CRManagementDB].[dbo].[Workflow]
                    WHERE WorkflowName = 'Development CR Workflow'
                      AND Active = 1
                );

                DECLARE @TestingStepID INT = (
                    SELECT TOP 1 StepID
                    FROM [CRManagementDB].[dbo].[WorkflowStep]
                    WHERE StepOrder = 3
                      AND WorkflowID = @WorkflowID
                      AND Active = 1
                );

                DECLARE @TestingRollBackStepOrder INT = (
                    SELECT TOP 1 RollBackStepOrder
                    FROM [CRManagementDB].[dbo].[WorkflowStep]
                    WHERE StepID = @TestingStepID
                );

                DECLARE @NextStepID INT = (
                    SELECT TOP 1 StepID
                    FROM [CRManagementDB].[dbo].[WorkflowStep]
                    WHERE WorkflowID = @WorkflowID
                      AND Active = 1
                      AND StepOrder = CASE
                            WHEN @IsPassed = 1 THEN 8
                            ELSE @TestingRollBackStepOrder
                          END
                );

                DECLARE @TargetStatusID INT = (
                    SELECT TOP 1 StatusID
                    FROM [CRManagementDB].[dbo].[CRStatus]
                    WHERE StatusName = @TargetStatusName
                      AND Active = 1
                );

                IF @WorkflowID IS NULL
                   OR @TestingStepID IS NULL
                   OR @NextStepID IS NULL
                   OR @TargetStatusID IS NULL
                BEGIN
                    SELECT CAST(0 AS BIT);
                    RETURN;
                END;

                DECLARE @TestID INT = (
                    SELECT TOP 1 TestID
                    FROM [CRManagementDB].[dbo].[Testing]
                    WHERE CRID = @CRID
                      AND Active = 1
                      AND IsPassed IS NULL
                    ORDER BY TestCycleNumber DESC
                );

                IF @TestID IS NULL
                BEGIN
                    SELECT CAST(0 AS BIT);
                    RETURN;
                END;

                DECLARE @TestingApprovalID INT = (
                    SELECT TOP 1 ApprovalID
                    FROM [CRManagementDB].[dbo].[Approval]
                    WHERE CRID = @CRID
                      AND StepID = @TestingStepID
                      AND Active = 1
                      AND IsApproved IS NULL
                    ORDER BY ApprovalID DESC
                );

                IF @TestingApprovalID IS NULL
                BEGIN
                    SELECT CAST(0 AS BIT);
                    RETURN;
                END;

                DECLARE @NextAssignedTo NVARCHAR(100);

                IF @IsPassed = 1
                BEGIN
                    -- Pass: assign to the original Division Head.
                    DECLARE @DivHeadStepID INT = (
                        SELECT TOP 1 StepID
                        FROM [CRManagementDB].[dbo].[WorkflowStep]
                        WHERE StepOrder = 1
                          AND WorkflowID = @WorkflowID
                          AND Active = 1
                    );

                    SELECT TOP 1 @NextAssignedTo = AssignedTo
                    FROM [CRManagementDB].[dbo].[Approval]
                    WHERE CRID = @CRID
                      AND StepID = @DivHeadStepID
                      AND Active = 1
                    ORDER BY ApprovalID ASC;
                END
                ELSE
                BEGIN
                    -- Fail: assign back to the latest Developer Implementation user.
                    DECLARE @DevImplStepID INT = (
                        SELECT TOP 1 StepID
                        FROM [CRManagementDB].[dbo].[WorkflowStep]
                        WHERE StepOrder = 7
                          AND WorkflowID = @WorkflowID
                          AND Active = 1
                    );

                    SELECT TOP 1 @NextAssignedTo = AssignedTo
                    FROM [CRManagementDB].[dbo].[Approval]
                    WHERE CRID = @CRID
                      AND StepID = @DevImplStepID
                      AND Active = 1
                    ORDER BY ApprovalID DESC;
                END;

                IF @NextAssignedTo IS NULL
                BEGIN
                    SELECT CAST(0 AS BIT);
                    RETURN;
                END;

                BEGIN TRY

                    BEGIN TRANSACTION;

                    UPDATE [CRManagementDB].[dbo].[Testing]
                    SET TestResult = @TestResult,
                        TestingDate = @Now,
                        IsPassed = @IsPassed,
                        ReturnedFrom = @EmpId
                    WHERE TestID = @TestID
                      AND Active = 1;

                    IF @@ROWCOUNT = 0
                    BEGIN
                        ROLLBACK TRANSACTION;
                        SELECT CAST(0 AS BIT);
                        RETURN;
                    END;

                    UPDATE [CRManagementDB].[dbo].[Approval]
                    SET IsApproved = @IsPassed,
                        ApprovalDate = @Now,
                        Decision = @Decision
                    WHERE ApprovalID = @TestingApprovalID
                      AND IsApproved IS NULL;

                    IF @@ROWCOUNT = 0
                    BEGIN
                        ROLLBACK TRANSACTION;
                        SELECT CAST(0 AS BIT);
                        RETURN;
                    END;

                    -- Close any other pending Testing approvals.
                    UPDATE [CRManagementDB].[dbo].[Approval]
                    SET IsApproved = @IsPassed,
                        ApprovalDate = @Now,
                        Decision = 'Assigned'
                    WHERE CRID = @CRID
                      AND StepID = @TestingStepID
                      AND Active = 1
                      AND IsApproved IS NULL
                      AND ApprovalID <> @TestingApprovalID;

                    -- Create the next workflow approval.
                    INSERT INTO [CRManagementDB].[dbo].[Approval]
                        (
                            CRID,
                            StepID,
                            AssignedBy,
                            AssignedTo,
                            AssignedDate,
                            Active,
                            Comments
                        )
                    VALUES
                        (
                            @CRID,
                            @NextStepID,
                            @EmpId,
                            @NextAssignedTo,
                            @Now,
                            1,
                            'Approved'
                        );

                    UPDATE [CRManagementDB].[dbo].[ChangeRequest]
                    SET StatusID = @TargetStatusID
                    WHERE CRID = @CRID
                      AND Active = 1;

                    IF @@ROWCOUNT = 0
                    BEGIN
                        ROLLBACK TRANSACTION;
                        SELECT CAST(0 AS BIT);
                        RETURN;
                    END;

                    COMMIT TRANSACTION;

                    SELECT CAST(1 AS BIT);

                END TRY
                BEGIN CATCH

                    IF @@TRANCOUNT > 0
                        ROLLBACK TRANSACTION;

                    THROW;

                END CATCH;
            ";

            var parameters = new DynamicParameters();

            parameters.Add("@CRID", crId);
            parameters.Add("@EmpId", empId);
            parameters.Add("@TestResult", testResult);
            parameters.Add("@IsPassed", isPass);
            parameters.Add("@Decision", isPass ? "Test Passed" : "Test Failed");
            parameters.Add(
                "@TargetStatusName",
                isPass ? passTargetStatusName : failTargetStatusName);
            parameters.Add("@Now", DateTime.Now);

            var successObj = _connectionService.ExecuteScalar(sql, parameters);

            bool success =
                successObj != null &&
                successObj != DBNull.Value &&
                Convert.ToBoolean(successObj);

            if (!success)
                return false;

            // Save uploaded QA report attachments.
            await SaveAttachmentGroupAsync(
                crId,
                collection,
                "TestResultFiles",
                "QA Report",
                userName);

            // Write audit records.
            WriteRelatedTableAuditChanges(
                relatedAuditBefore,
                crId,
                empId,
                "CreateTesting");

            // Retrieve Change Request details.
            var cr = GetChangeRequest(crId);

            if (cr == null)
            {
                throw new InvalidOperationException(
                    $"Change Request not found: {crId}");
            }

            string requestedByUserId;
            string assignToUserId;
            string templateName;
            string subject;

            if (isPass)
            {

                const string getUsersSql = @"
                    SELECT TOP 1
                        A.AssignedBy,
                        A.AssignedTo
                    FROM [CRManagementDB].[dbo].[Approval] A
                    INNER JOIN [CRManagementDB].[dbo].[WorkflowStep] WS
                        ON WS.StepID = A.StepID
                    INNER JOIN [CRManagementDB].[dbo].[Workflow] W
                        ON W.WorkflowID = WS.WorkflowID
                    WHERE A.CRID = @CRID
                      AND WS.StepOrder = 8
                      AND W.WorkflowName = 'Development CR Workflow'
                      AND WS.Active = 1
                      AND W.Active = 1
                      AND A.Active = 1
                    ORDER BY A.ApprovalID DESC;
                ";

                var assignedTable = _connectionService.ReturnWithPara(
                    getUsersSql,
                    new DynamicParameters(new { CRID = crId }));

                if (assignedTable == null || assignedTable.Rows.Count == 0)
                {
                    throw new InvalidOperationException(
                        $"StepOrder 8 approval users not found for CR: {crId}");
                }

                requestedByUserId =
                    assignedTable.Rows[0]["AssignedBy"]?.ToString();

                assignToUserId =
                    assignedTable.Rows[0]["AssignedTo"]?.ToString();

                templateName = "TestingPassed";
                subject = "CR Management System | Testing Passed - Approval Required";
            }
            else
            {

                const string getUsersSql = @"
                    SELECT
                        (
                            SELECT TOP 1 A.AssignedTo
                            FROM [CRManagementDB].[dbo].[Approval] A
                            INNER JOIN [CRManagementDB].[dbo].[WorkflowStep] WS
                                ON WS.StepID = A.StepID
                            INNER JOIN [CRManagementDB].[dbo].[Workflow] W
                                ON W.WorkflowID = WS.WorkflowID
                            WHERE A.CRID = @CRID
                              AND WS.StepOrder = 3
                              AND W.WorkflowName = 'Development CR Workflow'
                              AND WS.Active = 1
                              AND W.Active = 1
                              AND A.Active = 1
                              AND A.AssignedTo IS NOT NULL
                            ORDER BY A.ApprovalID DESC
                        ) AS RequestedByUserID,

                        (
                            SELECT TOP 1 A.AssignedTo
                            FROM [CRManagementDB].[dbo].[Approval] A
                            INNER JOIN [CRManagementDB].[dbo].[WorkflowStep] WS
                                ON WS.StepID = A.StepID
                            INNER JOIN [CRManagementDB].[dbo].[Workflow] W
                                ON W.WorkflowID = WS.WorkflowID
                            WHERE A.CRID = @CRID
                              AND WS.StepOrder = 7
                              AND W.WorkflowName = 'Development CR Workflow'
                              AND WS.Active = 1
                              AND W.Active = 1
                              AND A.Active = 1
                              AND A.AssignedTo IS NOT NULL
                            ORDER BY A.ApprovalID DESC
                        ) AS ApproverUserID;
                ";

                var assignedTable = _connectionService.ReturnWithPara(
                    getUsersSql,
                    new DynamicParameters(new { CRID = crId }));

                if (assignedTable == null || assignedTable.Rows.Count == 0)
                {
                    throw new InvalidOperationException(
                        $"StepOrder 3 and StepOrder 7 users not found for CR: {crId}");
                }

                requestedByUserId =
                    assignedTable.Rows[0]["RequestedByUserID"]?.ToString();

                assignToUserId =
                    assignedTable.Rows[0]["ApproverUserID"]?.ToString();

                templateName = "TestingFailed";
                subject = "CR Management System | Testing Failed - Development Action Required";
            }

            // Validate user IDs.
            if (string.IsNullOrWhiteSpace(requestedByUserId) ||
                string.IsNullOrWhiteSpace(assignToUserId))
            {
                throw new InvalidOperationException(
                    $"Required workflow user assignments are missing for CR: {crId}");
            }

            // Retrieve user details.
            var requestedByUser = GetUser(requestedByUserId);
            var assignToUser = GetUser(assignToUserId);

            if (requestedByUser == null || assignToUser == null)
            {
                throw new InvalidOperationException(
                    $"Unable to retrieve workflow user details for CR: {crId}");
            }

            if (string.IsNullOrWhiteSpace(assignToUser.Email))
            {
                throw new InvalidOperationException(
                    $"Email address is missing for assigned user: {assignToUserId}");
            }

            // Populate email model.
            cr.RequestedBy = requestedByUser.FullName;
            cr.ApproverUserName = assignToUser.FullName;

            // Get CC users: Step 1 AssignedBy, Step 7 AssignedTo, Step 3 AssignedTo
            const string getCcUsersSql = @"
                SELECT
                    WS.StepOrder,
                    A.AssignedBy,
                    A.AssignedTo
                FROM [CRManagementDB].[dbo].[Approval] A
                INNER JOIN [CRManagementDB].[dbo].[WorkflowStep] WS
                    ON WS.StepID = A.StepID
                INNER JOIN [CRManagementDB].[dbo].[Workflow] W
                    ON W.WorkflowID = WS.WorkflowID
                WHERE A.CRID = @CRID
                  AND WS.StepOrder IN (1, 3, 7)
                  AND WS.Active = 1
                  AND W.WorkflowName = 'Development CR Workflow'
                  AND W.Active = 1
                  AND A.Active = 1
                ORDER BY A.ApprovalID DESC;";

            var ccParams = new DynamicParameters();
            ccParams.Add("@CRID", crId);

            var ccUsersTable = _connectionService.ReturnWithPara(
                getCcUsersSql,
                ccParams);

            var ccEmployeeIds = new HashSet<string>(
                StringComparer.OrdinalIgnoreCase);

            if (ccUsersTable != null)
            {
                foreach (DataRow row in ccUsersTable.Rows)
                {
                    int stepOrder = Convert.ToInt32(row["StepOrder"]);

                    string assignedBy = row["AssignedBy"]?.ToString()?.Trim();
                    string assignedTo = row["AssignedTo"]?.ToString()?.Trim();

                    // StepOrder 1 - AssignedBy
                    if (stepOrder == 1 &&
                        !string.IsNullOrWhiteSpace(assignedBy))
                    {
                        ccEmployeeIds.Add(assignedBy);
                    }

                    // StepOrder 3 and 7 - AssignedTo
                    if ((stepOrder == 3 || stepOrder == 7) &&
                        !string.IsNullOrWhiteSpace(assignedTo))
                    {
                        ccEmployeeIds.Add(assignedTo);
                    }
                }
            }

            // Prepare CC email list
            List<string> ccEmails = new List<string>
            {
                "dilushac@vallibelfinance.com",
                "nipunish@vallibelfinance.com"
            };

            // Resolve employee IDs to email addresses
            foreach (string employeeId in ccEmployeeIds)
            {
                var ccUser = GetUser(employeeId);

                if (ccUser != null &&
                    !string.IsNullOrWhiteSpace(ccUser.Email))
                {
                    ccEmails.Add(ccUser.Email.Trim());
                }
            }

            // Remove duplicate email addresses
            ccEmails = ccEmails
                .Where(email => !string.IsNullOrWhiteSpace(email))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            // Send the appropriate notification.
            var request = new EmailRequest
            {
                To = assignToUser.Email,
                Subject = subject,
                TemplateName = templateName,
                ccEmailsModel = ccEmails,
                Model = crId,
                CrModel = cr
            };

            await _emailService.SendAsync(request);
            //InsertEmailNotification(
            //    crId, assignToUserId, GetStepIdByOrder(isPass ? 8 : 7),
            //    assignToUser.Email, templateName);

            return true;
        }


        public async Task<bool> AssignFinalApproverAsync(
            int crId,
            int approverId,
            string approvedByEmpId)
        {
            if (crId <= 0)
                throw new ArgumentException("Invalid Change Request.");

            if (approverId <= 0)
                throw new ArgumentException("Please select a valid user to assign.");

            if (string.IsNullOrWhiteSpace(approvedByEmpId))
                throw new ArgumentException("Approving employee number is required.");

            approvedByEmpId = approvedByEmpId.Trim();

            var relatedAuditBefore = CaptureRelatedAuditSnapshot(crId);

            const string sql = @"
                SET NOCOUNT ON;

                DECLARE @WorkflowID INT = (
                    SELECT TOP 1 WorkflowID
                    FROM [CRManagementDB].[dbo].[Workflow]
                    WHERE WorkflowName = 'Development CR Workflow'
                      AND Active = 1
                );

                DECLARE @DeptHeadStepID INT = (
                    SELECT TOP 1 StepID
                    FROM [CRManagementDB].[dbo].[WorkflowStep]
                    WHERE StepOrder = 8
                      AND WorkflowID = @WorkflowID
                      AND Active = 1
                );

                DECLARE @FinalApprovalStepID INT = (
                    SELECT TOP 1 StepID
                    FROM [CRManagementDB].[dbo].[WorkflowStep]
                    WHERE StepOrder = 9
                      AND WorkflowID = @WorkflowID
                      AND Active = 1
                );

                DECLARE @TargetStatusID INT = (
                    SELECT TOP 1 StatusID
                    FROM [CRManagementDB].[dbo].[CRStatus]
                    WHERE StatusName = 'FinalApprovalPending'
                      AND Active = 1
                );

                IF @WorkflowID IS NULL
                   OR @DeptHeadStepID IS NULL
                   OR @FinalApprovalStepID IS NULL
                   OR @TargetStatusID IS NULL
                BEGIN
                    SELECT CAST(0 AS BIT);
                    RETURN;
                END;

                DECLARE @DeptHeadApprovalID INT = (
                    SELECT TOP 1 ApprovalID
                    FROM [CRManagementDB].[dbo].[Approval]
                    WHERE CRID = @CRID
                      AND StepID = @DeptHeadStepID
                      AND Active = 1
                      AND IsApproved IS NULL
                    ORDER BY ApprovalID DESC
                );

                BEGIN TRY

                    BEGIN TRANSACTION;

                    IF @DeptHeadApprovalID IS NOT NULL
                    BEGIN
                        UPDATE [CRManagementDB].[dbo].[Approval]
                        SET IsApproved = 1,
                            Decision = 'Division Head Approved',
                            ApprovalDate = @Now
                        WHERE ApprovalID = @DeptHeadApprovalID;
                    END;

                    INSERT INTO [CRManagementDB].[dbo].[Approval]
                        (
                            CRID,
                            StepID,
                            AssignedBy,
                            AssignedTo,
                            AssignedDate,
                            Active
                        )
                    VALUES
                        (
                            @CRID,
                            @FinalApprovalStepID,
                            @ApprovedByEmpId,
                            @ApproverID,
                            @Now,
                            1
                        );

                    UPDATE [CRManagementDB].[dbo].[ChangeRequest]
                    SET StatusID = @TargetStatusID
                    WHERE CRID = @CRID
                      AND Active = 1;

                    IF @@ROWCOUNT = 0
                    BEGIN
                        ROLLBACK TRANSACTION;
                        SELECT CAST(0 AS BIT);
                        RETURN;
                    END;

                    COMMIT TRANSACTION;

                    SELECT CAST(1 AS BIT);

                END TRY
                BEGIN CATCH

                    IF @@TRANCOUNT > 0
                        ROLLBACK TRANSACTION;

                    THROW;

                END CATCH;
            ";

            var parameters = new DynamicParameters();

            parameters.Add("@CRID", crId);
            parameters.Add("@ApproverID", approverId);
            parameters.Add("@ApprovedByEmpId", approvedByEmpId);
            parameters.Add("@Now", DateTime.Now);

            var successObj = _connectionService.ExecuteScalar(sql, parameters);

            bool success =
                successObj != null &&
                successObj != DBNull.Value &&
                Convert.ToBoolean(successObj);

            if (!success)
                return false;

            // Write audit records after successful database transaction.
            WriteRelatedTableAuditChanges(
                relatedAuditBefore,
                crId,
                approvedByEmpId,
                "AssignFinalApprover");

            // Retrieve Change Request details.
            var cr = GetChangeRequest(crId);

            if (cr == null)
            {
                throw new InvalidOperationException(
                    $"Change Request not found: {crId}");
            }

            // StepOrder 9 AssignedTo = RequestedBy and ApproverUserName.
            const string getFinalApproverSql = @"
                SELECT TOP 1
                    A.AssignedTo
                FROM [CRManagementDB].[dbo].[Approval] A
                INNER JOIN [CRManagementDB].[dbo].[WorkflowStep] WS
                    ON WS.StepID = A.StepID
                INNER JOIN [CRManagementDB].[dbo].[Workflow] W
                    ON W.WorkflowID = WS.WorkflowID
                WHERE A.CRID = @CRID
                  AND WS.StepOrder = 9
                  AND W.WorkflowName = 'Development CR Workflow'
                  AND WS.Active = 1
                  AND W.Active = 1
                  AND A.Active = 1
                ORDER BY A.ApprovalID DESC;
            ";

            var assignedParams = new DynamicParameters();
            assignedParams.Add("@CRID", crId);

            var assignedTable = _connectionService.ReturnWithPara(
                getFinalApproverSql,
                assignedParams);

            if (assignedTable == null || assignedTable.Rows.Count == 0)
            {
                throw new InvalidOperationException(
                    $"StepOrder 9 final approver not found for CR: {crId}");
            }

            string assignToUserId =
                assignedTable.Rows[0]["AssignedTo"]?.ToString();

            if (string.IsNullOrWhiteSpace(assignToUserId))
            {
                throw new InvalidOperationException(
                    $"StepOrder 9 AssignedTo is missing for CR: {crId}");
            }

            var assignToUser = GetUser(assignToUserId);

            if (assignToUser == null)
            {
                throw new InvalidOperationException(
                    $"Unable to retrieve final approver details for CR: {crId}");
            }

            if (string.IsNullOrWhiteSpace(assignToUser.Email))
            {
                throw new InvalidOperationException(
                    $"Email address is missing for final approver: {assignToUserId}");
            }

            // Both properties use StepOrder 9 AssignedTo.
            cr.RequestedBy = assignToUser.FullName;
            cr.ApproverUserName = assignToUser.FullName;

            // Get CC users: Step 1 AssignedBy, Step 1 AssignedTo, Step 7 AssignedTo
            const string getCcUsersSql = @"
                SELECT
                    WS.StepOrder,
                    A.AssignedBy,
                    A.AssignedTo
                FROM [CRManagementDB].[dbo].[Approval] A
                INNER JOIN [CRManagementDB].[dbo].[WorkflowStep] WS
                    ON WS.StepID = A.StepID
                INNER JOIN [CRManagementDB].[dbo].[Workflow] W
                    ON W.WorkflowID = WS.WorkflowID
                WHERE A.CRID = @CRID
                  AND WS.StepOrder IN (1, 7)
                  AND WS.Active = 1
                  AND W.WorkflowName = 'Development CR Workflow'
                  AND W.Active = 1
                  AND A.Active = 1
                ORDER BY A.ApprovalID DESC;";

            var ccParams = new DynamicParameters();
            ccParams.Add("@CRID", crId);

            var ccUsersTable = _connectionService.ReturnWithPara(
                getCcUsersSql,
                ccParams);

            var ccEmployeeIds = new HashSet<string>(
                StringComparer.OrdinalIgnoreCase);

            if (ccUsersTable != null)
            {
                foreach (DataRow row in ccUsersTable.Rows)
                {
                    int stepOrder = Convert.ToInt32(row["StepOrder"]);

                    string assignedBy = row["AssignedBy"]?.ToString()?.Trim();
                    string assignedTo = row["AssignedTo"]?.ToString()?.Trim();

                    // StepOrder 1 - AssignedBy
                    if (stepOrder == 1 &&
                        !string.IsNullOrWhiteSpace(assignedBy))
                    {
                        ccEmployeeIds.Add(assignedBy);
                    }

                    // StepOrder 1 and 7 - AssignedTo
                    if ((stepOrder == 1 || stepOrder == 7) &&
                        !string.IsNullOrWhiteSpace(assignedTo))
                    {
                        ccEmployeeIds.Add(assignedTo);
                    }
                }
            }

            // Prepare CC email list
            List<string> ccEmails = new List<string>
            {
                "dilushac@vallibelfinance.com",
                "nipunish@vallibelfinance.com"
            };

            // Resolve employee IDs to email addresses
            foreach (string employeeId in ccEmployeeIds)
            {
                var ccUser = GetUser(employeeId);

                if (ccUser != null &&
                    !string.IsNullOrWhiteSpace(ccUser.Email))
                {
                    ccEmails.Add(ccUser.Email.Trim());
                }
            }

            // Remove duplicate email addresses
            ccEmails = ccEmails
                .Where(email => !string.IsNullOrWhiteSpace(email))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            var request = new EmailRequest
            {
                To = assignToUser.Email,
                Subject = "CR Management System | Final Approval Required",
                TemplateName = "FinalApproval",
                ccEmailsModel = ccEmails,
                Model = crId,
                CrModel = cr
            };

            await _emailService.SendAsync(request);
            //InsertEmailNotification(
            //    crId, assignToUserId, GetStepIdByOrder(9),
            //    assignToUser.Email, "FinalApproval");

            return true;
        }
        public async Task<bool> AcceptDevAssessment(int crId, string empNo, string securityOfficerId)
        {
            var relatedAuditBefore = CaptureRelatedAuditSnapshot(crId);
            if (crId <= 0)
                throw new ArgumentException("Invalid Change Request.");

            static string CleanId(string? v)
            {
                v = (v ?? string.Empty).Trim();
                var slash = v.LastIndexOf('\\');
                if (slash >= 0) v = v.Substring(slash + 1);
                var dash = v.IndexOf(" - ", StringComparison.Ordinal);
                if (dash >= 0) v = v.Substring(0, dash);
                return v.Trim();
            }

            empNo = CleanId(empNo);
            securityOfficerId = CleanId(securityOfficerId);

            if (string.IsNullOrWhiteSpace(empNo))
                throw new ArgumentException("The logged-in user could not be determined.");
            if (string.IsNullOrWhiteSpace(securityOfficerId))
                throw new ArgumentException("Please select an IS Officer.");

            // ---- 1. StatusID of "AssessmentAccepted" ----
            const string getStatusIdSql = @"
                SELECT TOP (1) StatusID
                FROM [CRManagementDB].[dbo].[CRStatus]
                WHERE StatusName = @StatusName
                  AND Active = 1";

            var statusLookup = new DynamicParameters();
            statusLookup.Add("@StatusName", "AssessmentAccepted");

            var statusTable = _connectionService.ReturnWithPara(getStatusIdSql, statusLookup);
            if (statusTable == null || statusTable.Rows.Count == 0)
                throw new InvalidOperationException(
                    "Status 'AssessmentAccepted' was not found or is inactive in the CRStatus table.");

            int acceptedStatusId = Convert.ToInt32(statusTable.Rows[0]["StatusID"]);

            // ---- 1b. WorkflowID of "Development CR Workflow" ----
            const string getWorkflowIdSql = @"
                SELECT TOP (1) WorkflowID
                FROM Workflow
                WHERE WorkflowName = 'Development CR Workflow' AND Active = 1";

            var workflowIdObj = _connectionService.ExecuteScalar(getWorkflowIdSql);
            if (workflowIdObj == null || workflowIdObj == DBNull.Value)
                throw new InvalidOperationException("Workflow 'Development CR Workflow' was not found or is inactive.");

            int workflowId = Convert.ToInt32(workflowIdObj);

            // ---- 2. StepIDs by StepOrder, scoped to the workflow ----
            int GetStepIdByOrder(int stepOrder)
            {
                const string sql = @"
                    SELECT TOP (1) StepID
                    FROM [CRManagementDB].[dbo].[WorkflowStep]
                    WHERE StepOrder = @StepOrder
                      AND WorkflowID = @WorkflowID
                      AND Active = 1";

                var p = new DynamicParameters();
                p.Add("@StepOrder", stepOrder);
                p.Add("@WorkflowID", workflowId);

                var table = _connectionService.ReturnWithPara(sql, p);
                if (table == null || table.Rows.Count == 0)
                    throw new InvalidOperationException($"Workflow step with StepOrder {stepOrder} was not found or is inactive.");

                return Convert.ToInt32(table.Rows[0]["StepID"]);
            }

            int devDocStepId = GetStepIdByOrder(4); // Division Head Documentation Approval
            int securityStepId = GetStepIdByOrder(5); // Security

            // ---- 3. The logged-in user's pending Developer Documentation row ----
            const string findPendingSql = @"
                SELECT TOP (1) ApprovalID
                FROM Approval
                WHERE CRID = @CRID
                  AND StepID = @StepID
                  AND AssignedTo = @AssignedTo
                  AND Active = 1
                  AND IsApproved IS NULL
                  AND (Decision IS NULL OR Decision = '' OR Decision = 'Pending')
                ORDER BY ApprovalID DESC";

            var findParams = new DynamicParameters();
            findParams.Add("@CRID", crId);
            findParams.Add("@StepID", devDocStepId);
            findParams.Add("@AssignedTo", empNo);

            var pendingTable = _connectionService.ReturnWithPara(findPendingSql, findParams);
            if (pendingTable == null || pendingTable.Rows.Count == 0)
                throw new InvalidOperationException(
                    $"No pending Developer Documentation approval found for CR {crId} and user {empNo}.");

            int pendingApprovalId = Convert.ToInt32(pendingTable.Rows[0]["ApprovalID"]);

            // ---- 4. Insert the Security row for the IS Officer (skip if one is already pending) ----
            const string existsSql = @"
                SELECT TOP (1) ApprovalID
                FROM Approval
                WHERE CRID = @CRID
                  AND StepID = @StepID
                  AND AssignedTo = @AssignedTo
                  AND Active = 1
                  AND IsApproved IS NULL";

            var existsParams = new DynamicParameters();
            existsParams.Add("@CRID", crId);
            existsParams.Add("@StepID", securityStepId);
            existsParams.Add("@AssignedTo", securityOfficerId);

            var existsTable = _connectionService.ReturnWithPara(existsSql, existsParams);
            bool securityRowExists = existsTable != null && existsTable.Rows.Count > 0;

            // Changed: capture the Security Approval row's ApprovalID either way —
            // from SCOPE_IDENTITY() on a fresh insert, or from the existing row if
            // one is already pending for this officer — so we can notify them below.
            int securityApprovalId;

            if (!securityRowExists)
            {
                const string insertSql = @"
                    INSERT INTO Approval
                        (CRID, StepID, AssignedBy, AssignedTo, AssignedDate, Active)
                    VALUES
                        (@CRID, @StepID, @AssignedBy, @AssignedTo, @AssignedDate, @Active);
                    SELECT CAST(SCOPE_IDENTITY() AS INT);";

                var insertParams = new DynamicParameters();
                insertParams.Add("@CRID", crId);
                insertParams.Add("@StepID", securityStepId);
                insertParams.Add("@AssignedBy", empNo);
                insertParams.Add("@AssignedTo", securityOfficerId);
                insertParams.Add("@AssignedDate", DateTime.Now);
                insertParams.Add("@Active", true);

                var insertResult = await Task.Run(() => _connectionService.ExecuteScalar(insertSql, insertParams));
                securityApprovalId = insertResult != null && insertResult != DBNull.Value ? Convert.ToInt32(insertResult) : 0;

                if (securityApprovalId <= 0)
                    throw new InvalidOperationException("The Security approval row could not be created.");
            }
            else
            {
                // A pending Security row for this officer already exists — reuse its
                // ApprovalID so we can still notify (e.g. a prior send attempt failed).
                securityApprovalId = Convert.ToInt32(existsTable.Rows[0]["ApprovalID"]);
            }

            // ---- 5. Close the logged-in user's Developer Documentation row as accepted ----
            const string closeRowSql = @"
                UPDATE Approval
                SET IsApproved   = 1,
                    Decision     = @Decision,
                    ApprovalDate = @ApprovalDate
                WHERE ApprovalID = @ApprovalID";

            var closeParams = new DynamicParameters();
            closeParams.Add("@Decision", "Dev Docs Accepted");
            closeParams.Add("@ApprovalDate", DateTime.Now);
            closeParams.Add("@ApprovalID", pendingApprovalId);

            await Task.Run(() => _connectionService.ExecuteWithPara(closeRowSql, closeParams));

            // ---- 6. Set the Change Request status to AssessmentAccepted (looked up by name above) ----
            const string updateStatusSql = @"
                UPDATE ChangeRequest
                SET StatusID = @StatusID
                WHERE CRID = @CRID";

            var statusParams = new DynamicParameters();
            statusParams.Add("@StatusID", acceptedStatusId);
            statusParams.Add("@CRID", crId);

            int statusRows = await Task.Run(() => _connectionService.ExecuteWithPara(updateStatusSql, statusParams));

            WriteRelatedTableAuditChanges(relatedAuditBefore, crId, empNo, "AcceptDevAssessment");

            var cr = GetChangeRequest(crId);

            if (cr == null)
            {
                Console.WriteLine(
                    $"[AcceptDevAssessment] Change Request not found: {crId}");

                return false;
            }

            // Get StepOrder 4 and StepOrder 5 assigned users
            const string getAssignedUsersSql = @"
                SELECT
                    WS.StepOrder,
                    A.AssignedTo
                FROM Approval A
                INNER JOIN WorkflowStep WS
                    ON WS.StepID = A.StepID
                INNER JOIN Workflow W
                    ON W.WorkflowID = WS.WorkflowID
                WHERE A.CRID = @CRID
                  AND WS.StepOrder IN (4, 5)
                  AND WS.Active = 1
                  AND W.WorkflowName = 'Development CR Workflow'
                  AND W.Active = 1
                  AND A.Active = 1
                ORDER BY WS.StepOrder;";

            var assignedParams = new DynamicParameters();
            assignedParams.Add("@CRID", crId);

            var assignedTable = _connectionService.ReturnWithPara(
                getAssignedUsersSql,
                assignedParams);

            string step4AssignedTo = null;
            string step5AssignedTo = null;

            if (assignedTable != null)
            {
                foreach (DataRow row in assignedTable.Rows)
                {
                    int stepOrder = Convert.ToInt32(row["StepOrder"]);
                    string assignedTo = row["AssignedTo"]?.ToString();

                    if (stepOrder == 4)
                        step4AssignedTo = assignedTo;

                    if (stepOrder == 5)
                        step5AssignedTo = assignedTo;
                }
            }

            if (string.IsNullOrWhiteSpace(step4AssignedTo))
            {
                Console.WriteLine(
                    $"[AcceptDevAssessment] StepOrder 4 AssignedTo not found for CR: {crId}");

                return false;
            }

            if (string.IsNullOrWhiteSpace(step5AssignedTo))
            {
                Console.WriteLine(
                    $"[AcceptDevAssessment] StepOrder 5 AssignedTo not found for CR: {crId}");

                return false;
            }

            // Get user details
            var requestedUser = GetUser(step4AssignedTo);
            var assignToUser = GetUser(step5AssignedTo);

            if (requestedUser == null || assignToUser == null)
            {
                Console.WriteLine(
                    $"[AcceptDevAssessment] Unable to retrieve assigned user details for CR: {crId}");

                return false;
            }

            // Bind names to ChangeRequest model
            cr.RequestedBy = requestedUser.FullName;
            cr.ApproverUserName = assignToUser.FullName;

            // Get CC users: Step 1 AssignedBy, Step 1 AssignedTo, Step 2 AssignedTo
            const string getCcUsersSql = @"
                SELECT
                    WS.StepOrder,
                    A.AssignedBy,
                    A.AssignedTo
                FROM Approval A
                INNER JOIN WorkflowStep WS
                    ON WS.StepID = A.StepID
                INNER JOIN Workflow W
                    ON W.WorkflowID = WS.WorkflowID
                WHERE A.CRID = @CRID
                    AND WS.StepOrder IN (1, 2)
                    AND WS.Active = 1
                    AND W.WorkflowName = 'Development CR Workflow'
                    AND W.Active = 1
                    AND A.Active = 1
                ORDER BY A.ApprovalID DESC;";

            var ccParams = new DynamicParameters();
            ccParams.Add("@CRID", crId);

            var ccUsersTable = _connectionService.ReturnWithPara(
                getCcUsersSql, ccParams);

            var ccEmployeeIds = new HashSet<string>(
                StringComparer.OrdinalIgnoreCase);

            if (ccUsersTable != null)
            {
                foreach (DataRow row in ccUsersTable.Rows)
                {
                    int stepOrder = Convert.ToInt32(row["StepOrder"]);

                    string assignedBy = row["AssignedBy"]?.ToString()?.Trim();
                    string assignedTo = row["AssignedTo"]?.ToString()?.Trim();

                    // Step Order 1 - AssignedBy
                    if (stepOrder == 1 &&
                        !string.IsNullOrWhiteSpace(assignedBy))
                    {
                        ccEmployeeIds.Add(assignedBy);
                    }

                    // Step Order 1 - AssignedTo
                    if (stepOrder == 1 &&
                        !string.IsNullOrWhiteSpace(assignedTo))
                    {
                        ccEmployeeIds.Add(assignedTo);
                    }

                    // Step Order 2 - AssignedTo
                    if (stepOrder == 2 &&
                        !string.IsNullOrWhiteSpace(assignedTo))
                    {
                        ccEmployeeIds.Add(assignedTo);
                    }
                }
            }

            // Prepare CC email list
            List<string> ccEmails = new List<string>
            {
                "dilushac@vallibelfinance.com",
                "nipunish@vallibelfinance.com"
            };

            // Resolve employee IDs to email addresses
            foreach (string employeeId in ccEmployeeIds)
            {
                var ccUser = GetUser(employeeId);

                if (ccUser != null &&
                    !string.IsNullOrWhiteSpace(ccUser.Email))
                {
                    ccEmails.Add(ccUser.Email.Trim());
                }
            }

            // Remove duplicate email addresses
            ccEmails = ccEmails
                .Where(email => !string.IsNullOrWhiteSpace(email))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            var request = new EmailRequest
            {
                To = assignToUser.Email,
                Subject = "CR Management System | Security Review Assigned",
                TemplateName = "ISOfficerApprovalRequest",
                ccEmailsModel = ccEmails,
                Model = crId,
                CrModel = cr
            };

            await _emailService.SendAsync(request);
            //InsertEmailNotification(
            //    crId, step5AssignedTo, GetStepIdByOrder(5),
            //    assignToUser.Email, "ISOfficerApprovalRequest");

            return statusRows > 0;
        }
        public async Task<bool> ReturnDevAssessment(int crId, string empNo)
        {
            var relatedAuditBefore = CaptureRelatedAuditSnapshot(crId);
            if (crId <= 0)
                throw new ArgumentException("Invalid Change Request.");

            if (string.IsNullOrWhiteSpace(empNo))
                throw new ArgumentException("Employee number is required.");

            empNo = empNo.Trim();

            const string sql = @"
                DECLARE @WorkflowID INT = (
                    SELECT TOP 1 WorkflowID FROM [CRManagementDB].[dbo].[Workflow]
                    WHERE WorkflowName = 'Development CR Workflow' AND Active = 1);

                DECLARE @DivHeadStepID INT = (
                    SELECT TOP 1 StepID FROM [CRManagementDB].[dbo].[WorkflowStep]
                    WHERE StepOrder = 4 AND WorkflowID = @WorkflowID AND Active = 1);

                DECLARE @DivHeadRollBackStepOrder INT = (
                    SELECT TOP 1 RollBackStepOrder FROM [CRManagementDB].[dbo].[WorkflowStep]
                    WHERE StepID = @DivHeadStepID);

                DECLARE @DevDocStepID INT = (
                    SELECT TOP 1 StepID FROM [CRManagementDB].[dbo].[WorkflowStep]
                    WHERE StepOrder = @DivHeadRollBackStepOrder AND WorkflowID = @WorkflowID AND Active = 1);

                DECLARE @AssessmentReturnedStatusID INT = (
                    SELECT TOP 1 StatusID FROM [CRManagementDB].[dbo].[CRStatus]
                    WHERE StatusName = 'AssessmentReturned' AND Active = 1);

                IF @WorkflowID IS NULL OR @DivHeadStepID IS NULL OR @DivHeadRollBackStepOrder IS NULL
                   OR @DevDocStepID IS NULL OR @AssessmentReturnedStatusID IS NULL
                BEGIN
                    SELECT CAST(0 AS BIT) AS Success;
                    RETURN;
                END

                DECLARE @ApprovalID INT = (
                    SELECT TOP 1 ApprovalID FROM [CRManagementDB].[dbo].[Approval]
                    WHERE CRID = @CRID AND StepID = @DivHeadStepID
                      AND Active = 1 AND IsApproved IS NULL
                      AND (Decision IS NULL OR Decision = '' OR Decision = 'Pending')
                      AND (AssignedTo = @EmpNo
                           OR AssignedTo LIKE @EmpNo + ' - %'
                           OR AssignedTo LIKE '%\' + @EmpNo)
                    ORDER BY ApprovalID DESC);

                IF @ApprovalID IS NULL
                BEGIN
                    SELECT CAST(0 AS BIT) AS Success;
                    RETURN;
                END

                DECLARE @DevUser NVARCHAR(200) = (
                    SELECT TOP 1 AssignedBy FROM [CRManagementDB].[dbo].[Approval]
                    WHERE ApprovalID = @ApprovalID);

                IF @DevUser IS NULL
                BEGIN
                    SELECT CAST(0 AS BIT) AS Success;
                    RETURN;
                END

                BEGIN TRANSACTION;

                UPDATE [CRManagementDB].[dbo].[Approval]
                SET IsApproved   = 0,
                    Decision     = 'Returned',
                    ApprovalDate = @Now
                WHERE ApprovalID = @ApprovalID;

                INSERT INTO [CRManagementDB].[dbo].[Approval]
                    (CRID, StepID, AssignedBy, AssignedTo, AssignedDate, Active)
                VALUES
                    (@CRID, @DevDocStepID, @EmpNo, @DevUser, @Now, 1);

                UPDATE [CRManagementDB].[dbo].[ChangeRequest]
                SET StatusID = @AssessmentReturnedStatusID
                WHERE CRID = @CRID AND Active = 1;

                COMMIT TRANSACTION;

                SELECT CAST(1 AS BIT) AS Success;";

            var parameters = new DynamicParameters();
            parameters.Add("@CRID", crId);
            parameters.Add("@EmpNo", empNo);
            parameters.Add("@Now", DateTime.Now);

            var success = _connectionService.ExecuteScalar(sql, parameters);
            bool returnDevAssessmentResult = success != null && success != DBNull.Value && Convert.ToBoolean(success);

            WriteRelatedTableAuditChanges(relatedAuditBefore, crId, empNo, "ReturnDevAssessment");

            if (!returnDevAssessmentResult)
                return false;


            var cr = GetChangeRequest(crId);

            if (cr == null)
            {
                throw new InvalidOperationException(
                    $"Change Request not found: {crId}");
            }


            const string getStep1UserSql = @"
                DECLARE @WorkflowID INT = (
                    SELECT TOP 1 WorkflowID
                    FROM [CRManagementDB].[dbo].[Workflow]
                    WHERE WorkflowName = 'Development CR Workflow'
                      AND Active = 1);

                SELECT TOP 1 A.AssignedTo
                FROM [CRManagementDB].[dbo].[Approval] A
                INNER JOIN [CRManagementDB].[dbo].[WorkflowStep] WS
                    ON WS.StepID = A.StepID
                WHERE A.CRID = @CRID
                  AND WS.StepOrder = 1
                  AND WS.WorkflowID = @WorkflowID
                  AND WS.Active = 1
                  AND A.Active = 1
                ORDER BY A.ApprovalID ASC;";

            const string getStep2UserSql = @"
                DECLARE @WorkflowID INT = (
                    SELECT TOP 1 WorkflowID
                    FROM [CRManagementDB].[dbo].[Workflow]
                    WHERE WorkflowName = 'Development CR Workflow'
                      AND Active = 1);

                SELECT TOP 1 A.AssignedTo
                FROM [CRManagementDB].[dbo].[Approval] A
                INNER JOIN [CRManagementDB].[dbo].[WorkflowStep] WS
                    ON WS.StepID = A.StepID
                WHERE A.CRID = @CRID
                  AND WS.StepOrder = 2
                  AND WS.WorkflowID = @WorkflowID
                  AND WS.Active = 1
                  AND A.Active = 1
                ORDER BY A.ApprovalID DESC;";

            var step1Params = new DynamicParameters();
            step1Params.Add("@CRID", crId);

            var step1Table = _connectionService.ReturnWithPara(
                getStep1UserSql,
                step1Params);

            if (step1Table == null || step1Table.Rows.Count == 0)
            {
                throw new InvalidOperationException(
                    $"StepOrder 1 approval user not found for CR: {crId}");
            }

            var step2Params = new DynamicParameters();
            step2Params.Add("@CRID", crId);

            var step2Table = _connectionService.ReturnWithPara(
                getStep2UserSql,
                step2Params);

            if (step2Table == null || step2Table.Rows.Count == 0)
            {
                throw new InvalidOperationException(
                    $"StepOrder 2 approval user not found for CR: {crId}");
            }

            string requestedByUserId =
                step1Table.Rows[0]["AssignedTo"]?.ToString();

            string assignToUserId =
                step2Table.Rows[0]["AssignedTo"]?.ToString();

            if (string.IsNullOrWhiteSpace(requestedByUserId) ||
                string.IsNullOrWhiteSpace(assignToUserId))
            {
                throw new InvalidOperationException(
                    $"StepOrder 1 or StepOrder 2 AssignedTo is missing for CR: {crId}");
            }


            var requestedByUser = GetUser(requestedByUserId);
            var assignToUser = GetUser(assignToUserId);

            if (requestedByUser == null || assignToUser == null)
            {
                throw new InvalidOperationException(
                    $"Unable to retrieve user details for CR: {crId}");
            }

            cr.RequestedBy = requestedByUser.FullName;
            cr.ApproverUserName = assignToUser.FullName;

            List<string> ccEmails = new List<string>
            {
                "dilushac@vallibelfinance.com",
                "nipunish@vallibelfinance.com"
            };

            var request = new EmailRequest
            {
                To = assignToUser.Email,
                Subject = "CR Management System | Development Documentation Returned - Notification",
                TemplateName = "DevDocsReturnToDeveloper",
                ccEmailsModel = ccEmails,
                Model = crId,
                CrModel = cr
            };

            await _emailService.SendAsync(request);
            //InsertEmailNotification(
            //    crId, assignToUserId, GetStepIdByOrder(2),
            //    assignToUser.Email, "DevDocsReturnToDeveloper");

            return true;
        }

        public async Task<bool> ApproveToDevelopmentAsync(int crId, string empNo)
        {
            var relatedAuditBefore = CaptureRelatedAuditSnapshot(crId);

            if (crId <= 0)
                throw new ArgumentException("Invalid Change Request.");

            empNo = (empNo ?? string.Empty).Trim();

            const string sql = @"
                DECLARE @WorkflowID INT = (
                    SELECT TOP 1 WorkflowID
                    FROM [CRManagementDB].[dbo].[Workflow]
                    WHERE WorkflowName = 'Development CR Workflow'
                      AND Active = 1);

                DECLARE @DeptHeadStepID INT = (
                    SELECT TOP 1 StepID
                    FROM [CRManagementDB].[dbo].[WorkflowStep]
                    WHERE StepOrder = 6
                      AND WorkflowID = @WorkflowID
                      AND Active = 1);

                DECLARE @DevDocStepID INT = (
                    SELECT TOP 1 StepID
                    FROM [CRManagementDB].[dbo].[WorkflowStep]
                    WHERE StepOrder = 2
                      AND WorkflowID = @WorkflowID
                      AND Active = 1);

                DECLARE @DevImplStepID INT = (
                    SELECT TOP 1 StepID
                    FROM [CRManagementDB].[dbo].[WorkflowStep]
                    WHERE StepOrder = 7
                      AND WorkflowID = @WorkflowID
                      AND Active = 1);

                DECLARE @DevelopmentApprovedStatusID INT = (
                    SELECT TOP 1 StatusID
                    FROM [CRManagementDB].[dbo].[CRStatus]
                    WHERE StatusName = 'DevelopmentApproved'
                      AND Active = 1);

                IF @WorkflowID IS NULL
                   OR @DeptHeadStepID IS NULL
                   OR @DevDocStepID IS NULL
                   OR @DevImplStepID IS NULL
                   OR @DevelopmentApprovedStatusID IS NULL
                BEGIN
                    SELECT CAST(0 AS BIT);
                    RETURN;
                END;

                DECLARE @ApprovalID INT = (
                    SELECT TOP 1 ApprovalID
                    FROM [CRManagementDB].[dbo].[Approval]
                    WHERE CRID = @CRID
                      AND StepID = @DeptHeadStepID
                      AND AssignedTo = @EmpNo
                      AND Active = 1
                      AND IsApproved IS NULL
                    ORDER BY ApprovalID DESC);

                IF @ApprovalID IS NULL
                BEGIN
                    SELECT CAST(0 AS BIT);
                    RETURN;
                END;

                DECLARE @DeveloperUser NVARCHAR(100) = (
                    SELECT TOP 1 AssignedTo
                    FROM [CRManagementDB].[dbo].[Approval]
                    WHERE CRID = @CRID
                      AND StepID = @DevDocStepID
                      AND Active = 1
                    ORDER BY ApprovalID ASC);

                IF @DeveloperUser IS NULL
                BEGIN
                    SELECT CAST(0 AS BIT);
                    RETURN;
                END;

                BEGIN TRY

                    BEGIN TRANSACTION;

                    UPDATE [CRManagementDB].[dbo].[Approval]
                    SET IsApproved = 1,
                        ApprovalDate = @Now,
                        Decision = 'Approved to Development'
                    WHERE ApprovalID = @ApprovalID;

                    INSERT INTO [CRManagementDB].[dbo].[Approval]
                        (CRID, StepID, AssignedBy, AssignedTo, AssignedDate, Active)
                    VALUES
                        (@CRID, @DevImplStepID, @EmpNo, @DeveloperUser, @Now, 1);

                    UPDATE [CRManagementDB].[dbo].[ChangeRequest]
                    SET StatusID = @DevelopmentApprovedStatusID
                    WHERE CRID = @CRID
                      AND Active = 1;

                    COMMIT TRANSACTION;

                    SELECT CAST(1 AS BIT);

                END TRY
                BEGIN CATCH

                    IF @@TRANCOUNT > 0
                        ROLLBACK TRANSACTION;

                    THROW;

                END CATCH;
            ";

            var parameters = new DynamicParameters();
            parameters.Add("@CRID", crId);
            parameters.Add("@EmpNo", empNo);
            parameters.Add("@Now", DateTime.Now);

            var success = _connectionService.ExecuteScalar(sql, parameters);

            bool approveToDevelopmentResult =
                success != null &&
                success != DBNull.Value &&
                Convert.ToBoolean(success);

            if (!approveToDevelopmentResult)
                return false;


            WriteRelatedTableAuditChanges(
                relatedAuditBefore,
                crId,
                empNo,
                "ApproveToDevelopment");


            var cr = GetChangeRequest(crId);

            if (cr == null)
            {
                throw new InvalidOperationException(
                    $"Change Request not found: {crId}");
            }


            const string getAssignedUsersSql = @"
                SELECT TOP 1
                    A.AssignedBy,
                    A.AssignedTo
                FROM [CRManagementDB].[dbo].[Approval] A
                INNER JOIN [CRManagementDB].[dbo].[WorkflowStep] WS
                    ON WS.StepID = A.StepID
                INNER JOIN [CRManagementDB].[dbo].[Workflow] W
                    ON W.WorkflowID = WS.WorkflowID
                WHERE A.CRID = @CRID
                  AND WS.StepOrder = 6
                  AND WS.Active = 1
                  AND W.WorkflowName = 'Development CR Workflow'
                  AND W.Active = 1
                  AND A.Active = 1
                ORDER BY A.ApprovalID DESC;";

            var assignedParams = new DynamicParameters();
            assignedParams.Add("@CRID", crId);

            var assignedTable = _connectionService.ReturnWithPara(
                getAssignedUsersSql,
                assignedParams);

            if (assignedTable == null || assignedTable.Rows.Count == 0)
            {
                throw new InvalidOperationException(
                    $"StepOrder 6 approval users not found for CR: {crId}");
            }

            string requestedByUserId =
                assignedTable.Rows[0]["AssignedBy"]?.ToString();

            string assignToUserId =
                assignedTable.Rows[0]["AssignedTo"]?.ToString();

            if (string.IsNullOrWhiteSpace(requestedByUserId) ||
                string.IsNullOrWhiteSpace(assignToUserId))
            {
                throw new InvalidOperationException(
                    $"StepOrder 6 AssignedBy or AssignedTo is missing for CR: {crId}");
            }


            var requestedByUser = GetUser(requestedByUserId);
            var assignToUser = GetUser(assignToUserId);

            if (requestedByUser == null || assignToUser == null)
            {
                throw new InvalidOperationException(
                    $"Unable to retrieve user details for CR: {crId}");
            }

            cr.RequestedBy = requestedByUser.FullName;
            cr.ApproverUserName = assignToUser.FullName;

            // Get CC users: Step 1 AssignedBy, Step 1 AssignedTo, Step 5 AssignedTo
            const string getCcUsersSql = @"
                SELECT
                    WS.StepOrder,
                    A.AssignedBy,
                    A.AssignedTo
                FROM [CRManagementDB].[dbo].[Approval] A
                INNER JOIN [CRManagementDB].[dbo].[WorkflowStep] WS
                    ON WS.StepID = A.StepID
                INNER JOIN [CRManagementDB].[dbo].[Workflow] W
                    ON W.WorkflowID = WS.WorkflowID
                WHERE A.CRID = @CRID
                  AND WS.StepOrder IN (1, 5)
                  AND WS.Active = 1
                  AND W.WorkflowName = 'Development CR Workflow'
                  AND W.Active = 1
                  AND A.Active = 1
                ORDER BY A.ApprovalID DESC;";

            var ccParams = new DynamicParameters();
            ccParams.Add("@CRID", crId);

            var ccUsersTable = _connectionService.ReturnWithPara(
                getCcUsersSql, ccParams);

            var ccEmployeeIds = new HashSet<string>(
                StringComparer.OrdinalIgnoreCase);

            if (ccUsersTable != null)
            {
                foreach (DataRow row in ccUsersTable.Rows)
                {
                    int stepOrder = Convert.ToInt32(row["StepOrder"]);

                    string assignedBy = row["AssignedBy"]?.ToString()?.Trim();
                    string assignedTo = row["AssignedTo"]?.ToString()?.Trim();

                    // Step Order 1 - AssignedBy
                    if (stepOrder == 1 &&
                        !string.IsNullOrWhiteSpace(assignedBy))
                    {
                        ccEmployeeIds.Add(assignedBy);
                    }

                    // Step Order 1 - AssignedTo
                    // Step Order 5 - AssignedTo
                    if ((stepOrder == 1 || stepOrder == 5) &&
                        !string.IsNullOrWhiteSpace(assignedTo))
                    {
                        ccEmployeeIds.Add(assignedTo);
                    }
                }
            }

            // Prepare CC email list
            List<string> ccEmails = new List<string>
            {
                "dilushac@vallibelfinance.com",
                "nipunish@vallibelfinance.com"
            };

            // Resolve employee IDs to email addresses
            foreach (string employeeId in ccEmployeeIds)
            {
                var ccUser = GetUser(employeeId);

                if (ccUser != null &&
                    !string.IsNullOrWhiteSpace(ccUser.Email))
                {
                    ccEmails.Add(ccUser.Email.Trim());
                }
            }

            // Remove duplicate email addresses
            ccEmails = ccEmails
                .Where(email => !string.IsNullOrWhiteSpace(email))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            var request = new EmailRequest
            {
                To = assignToUser.Email,
                Subject = "CR Management System | Approved for Development",
                TemplateName = "DeveloperImplementationApproval",
                ccEmailsModel = ccEmails,
                Model = crId,
                CrModel = cr
            };

            await _emailService.SendAsync(request);
            //InsertEmailNotification(
            //    crId, assignToUserId, GetStepIdByOrder(7),
            //    assignToUser.Email, "DeveloperImplementationApproval");

            return true;
        }





        public async Task<bool> ProceedToDevelopmentAsync(
            int crId,
            string uatLink,
            string empNo)
        {
            if (crId <= 0)
                throw new ArgumentException("Invalid Change Request.");

            if (string.IsNullOrWhiteSpace(uatLink))
                throw new ArgumentException("Please provide UAT Link.");

            if (string.IsNullOrWhiteSpace(empNo))
                throw new ArgumentException("Employee number is required.");

            uatLink = uatLink.Trim();
            empNo = empNo.Trim();

            var relatedAuditBefore = CaptureRelatedAuditSnapshot(crId);

            const string sql = @"
                SET NOCOUNT ON;

                DECLARE @WorkflowID INT = (
                    SELECT TOP 1 WorkflowID
                    FROM [CRManagementDB].[dbo].[Workflow]
                    WHERE WorkflowName = 'Development CR Workflow'
                      AND Active = 1
                );

                DECLARE @DevImplStepID INT = (
                    SELECT TOP 1 StepID
                    FROM [CRManagementDB].[dbo].[WorkflowStep]
                    WHERE StepOrder = 7
                      AND WorkflowID = @WorkflowID
                      AND Active = 1
                );

                DECLARE @TestingStepID INT = (
                    SELECT TOP 1 StepID
                    FROM [CRManagementDB].[dbo].[WorkflowStep]
                    WHERE StepOrder = 3
                      AND WorkflowID = @WorkflowID
                      AND Active = 1
                );

                DECLARE @DevReturnStatusID INT = (
                    SELECT TOP 1 StatusID
                    FROM [CRManagementDB].[dbo].[CRStatus]
                    WHERE StatusName = 'DevReturn'
                      AND Active = 1
                );

                IF @WorkflowID IS NULL
                   OR @DevImplStepID IS NULL
                   OR @TestingStepID IS NULL
                   OR @DevReturnStatusID IS NULL
                BEGIN
                    SELECT CAST(0 AS BIT);
                    RETURN;
                END;

                -- Get the current pending Developer Implementation approval.
                DECLARE @ApprovalID INT = (
                    SELECT TOP 1 ApprovalID
                    FROM [CRManagementDB].[dbo].[Approval]
                    WHERE CRID = @CRID
                      AND StepID = @DevImplStepID
                      AND AssignedTo = @EmpNo
                      AND IsApproved IS NULL
                      AND Active = 1
                    ORDER BY ApprovalID DESC
                );

                IF @ApprovalID IS NULL
                BEGIN
                    SELECT CAST(0 AS BIT);
                    RETURN;
                END;

                -- Get the previously assigned tester.
                DECLARE @TesterAssignedTo NVARCHAR(100) = (
                    SELECT TOP 1 AssignedTo
                    FROM [CRManagementDB].[dbo].[Approval]
                    WHERE CRID = @CRID
                      AND StepID = @TestingStepID
                      AND Active = 1
                      AND ApprovalDate IS NOT NULL
                    ORDER BY ApprovalID DESC
                );

                BEGIN TRY

                    BEGIN TRANSACTION;

                    -- Close Developer Implementation approval.
                    UPDATE [CRManagementDB].[dbo].[Approval]
                    SET IsApproved = 1,
                        ApprovalDate = @Now,
                        Comments = 'UAT Link Uploaded'
                    WHERE ApprovalID = @ApprovalID
                      AND IsApproved IS NULL
                      AND Active = 1;

                    IF @@ROWCOUNT = 0
                    BEGIN
                        ROLLBACK TRANSACTION;
                        SELECT CAST(0 AS BIT);
                        RETURN;
                    END;

                    -- Create a new Testing approval for the existing tester.
                    IF @TesterAssignedTo IS NOT NULL
                    BEGIN
                        INSERT INTO [CRManagementDB].[dbo].[Approval]
                            (
                                CRID,
                                StepID,
                                AssignedBy,
                                AssignedTo,
                                AssignedDate,
                                Active
                            )
                        VALUES
                            (
                                @CRID,
                                @TestingStepID,
                                @EmpNo,
                                @TesterAssignedTo,
                                @Now,
                                1
                            );
                    END;

                    -- Create a new Testing cycle.
                    INSERT INTO [CRManagementDB].[dbo].[Testing]
                        (
                            CRID,
                            TestCycleNumber,
                            TestResult,
                            UATLink,
                            TestingDate,
                            Active,
                            IsPassed,
                            ReturnedFrom
                        )
                    VALUES
                        (
                            @CRID,
                            (
                                SELECT ISNULL(MAX(TestCycleNumber), 0) + 1
                                FROM [CRManagementDB].[dbo].[Testing]
                                WHERE CRID = @CRID
                            ),
                            NULL,
                            @UATLink,
                            NULL,
                            1,
                            NULL,
                            NULL
                        );

                    -- Update Change Request status.
                    UPDATE [CRManagementDB].[dbo].[ChangeRequest]
                    SET StatusID = @DevReturnStatusID
                    WHERE CRID = @CRID
                      AND Active = 1;

                    IF @@ROWCOUNT = 0
                    BEGIN
                        ROLLBACK TRANSACTION;
                        SELECT CAST(0 AS BIT);
                        RETURN;
                    END;

                    COMMIT TRANSACTION;

                    SELECT CAST(1 AS BIT);

                END TRY
                BEGIN CATCH

                    IF @@TRANCOUNT > 0
                        ROLLBACK TRANSACTION;

                    THROW;

                END CATCH;
            ";

            var parameters = new DynamicParameters();

            parameters.Add("@CRID", crId);
            parameters.Add("@EmpNo", empNo);
            parameters.Add("@UATLink", uatLink);
            parameters.Add("@Now", DateTime.Now);

            var success = _connectionService.ExecuteScalar(sql, parameters);

            bool proceedToDevelopmentResult =
                success != null &&
                success != DBNull.Value &&
                Convert.ToBoolean(success);

            if (!proceedToDevelopmentResult)
                return false;

            // Write audit records after successful database transaction.
            WriteRelatedTableAuditChanges(
                relatedAuditBefore,
                crId,
                empNo,
                "ProceedToDevelopment"
            );

            // Retrieve Change Request details.
            var cr = GetChangeRequest(crId);

            if (cr == null)
            {
                throw new InvalidOperationException(
                    $"Change Request not found: {crId}");
            }

            // StepOrder 6 AssignedTo = RequestedBy
            // StepOrder 3 AssignedTo = ApproverUserName
            const string getAssignedUsersSql = @"
                SELECT
                    (
                        SELECT TOP 1 A.AssignedTo
                        FROM [CRManagementDB].[dbo].[Approval] A
                        INNER JOIN [CRManagementDB].[dbo].[WorkflowStep] WS
                            ON WS.StepID = A.StepID
                        INNER JOIN [CRManagementDB].[dbo].[Workflow] W
                            ON W.WorkflowID = WS.WorkflowID
                        WHERE A.CRID = @CRID
                          AND WS.StepOrder = 6
                          AND W.WorkflowName = 'Development CR Workflow'
                          AND WS.Active = 1
                          AND W.Active = 1
                          AND A.Active = 1
                          AND A.AssignedTo IS NOT NULL
                        ORDER BY A.ApprovalID DESC
                    ) AS RequestedByUserID,

                    (
                        SELECT TOP 1 A.AssignedTo
                        FROM [CRManagementDB].[dbo].[Approval] A
                        INNER JOIN [CRManagementDB].[dbo].[WorkflowStep] WS
                            ON WS.StepID = A.StepID
                        INNER JOIN [CRManagementDB].[dbo].[Workflow] W
                            ON W.WorkflowID = WS.WorkflowID
                        WHERE A.CRID = @CRID
                          AND WS.StepOrder = 3
                          AND W.WorkflowName = 'Development CR Workflow'
                          AND WS.Active = 1
                          AND W.Active = 1
                          AND A.Active = 1
                          AND A.AssignedTo IS NOT NULL
                        ORDER BY A.ApprovalID DESC
                    ) AS ApproverUserID;
            ";

            var assignedParams = new DynamicParameters();
            assignedParams.Add("@CRID", crId);

            var assignedTable = _connectionService.ReturnWithPara(
                getAssignedUsersSql,
                assignedParams
            );

            if (assignedTable == null || assignedTable.Rows.Count == 0)
            {
                throw new InvalidOperationException(
                    $"Unable to retrieve StepOrder 6 and StepOrder 3 users for CR: {crId}");
            }

            string requestedByUserId =
                assignedTable.Rows[0]["RequestedByUserID"]?.ToString();

            string approverUserId =
                assignedTable.Rows[0]["ApproverUserID"]?.ToString();

            if (string.IsNullOrWhiteSpace(requestedByUserId) ||
                string.IsNullOrWhiteSpace(approverUserId))
            {
                throw new InvalidOperationException(
                    $"StepOrder 6 or StepOrder 3 AssignedTo user is missing for CR: {crId}");
            }

            // Retrieve user details.
            var requestedByUser = GetUser(requestedByUserId);
            var approverUser = GetUser(approverUserId);

            if (requestedByUser == null || approverUser == null)
            {
                throw new InvalidOperationException(
                    $"Unable to retrieve user details for CR: {crId}");
            }

            if (string.IsNullOrWhiteSpace(approverUser.Email))
            {
                throw new InvalidOperationException(
                    $"Email address is missing for StepOrder 3 user: {approverUserId}");
            }

            // Populate email template model.
            cr.RequestedBy = requestedByUser.FullName;
            cr.ApproverUserName = approverUser.FullName;

            // Get CC users: Step 1 AssignedBy, Step 1 AssignedTo, Step 7 AssignedTo
            const string getCcUsersSql = @"
                SELECT
                    WS.StepOrder,
                    A.AssignedBy,
                    A.AssignedTo
                FROM [CRManagementDB].[dbo].[Approval] A
                INNER JOIN [CRManagementDB].[dbo].[WorkflowStep] WS
                    ON WS.StepID = A.StepID
                INNER JOIN [CRManagementDB].[dbo].[Workflow] W
                    ON W.WorkflowID = WS.WorkflowID
                WHERE A.CRID = @CRID
                  AND WS.StepOrder IN (1, 7)
                  AND WS.Active = 1
                  AND W.WorkflowName = 'Development CR Workflow'
                  AND W.Active = 1
                  AND A.Active = 1
                ORDER BY A.ApprovalID DESC;";

            var ccParams = new DynamicParameters();
            ccParams.Add("@CRID", crId);

            var ccUsersTable = _connectionService.ReturnWithPara(
                getCcUsersSql, ccParams);

            var ccEmployeeIds = new HashSet<string>(
                StringComparer.OrdinalIgnoreCase);

            if (ccUsersTable != null)
            {
                foreach (DataRow row in ccUsersTable.Rows)
                {
                    int stepOrder = Convert.ToInt32(row["StepOrder"]);

                    string assignedBy = row["AssignedBy"]?.ToString()?.Trim();
                    string assignedTo = row["AssignedTo"]?.ToString()?.Trim();

                    // Step Order 1 - AssignedBy
                    if (stepOrder == 1 &&
                        !string.IsNullOrWhiteSpace(assignedBy))
                    {
                        ccEmployeeIds.Add(assignedBy);
                    }

                    // Step Order 1 - AssignedTo and Step Order 7 - AssignedTo
                    if ((stepOrder == 1 || stepOrder == 7) &&
                        !string.IsNullOrWhiteSpace(assignedTo))
                    {
                        ccEmployeeIds.Add(assignedTo);
                    }
                }
            }

            // Prepare CC email list
            List<string> ccEmails = new List<string>
            {
                "dilushac@vallibelfinance.com",
                "nipunish@vallibelfinance.com"
            };

            // Resolve employee IDs to email addresses
            foreach (string employeeId in ccEmployeeIds)
            {
                var ccUser = GetUser(employeeId);

                if (ccUser != null &&
                    !string.IsNullOrWhiteSpace(ccUser.Email))
                {
                    ccEmails.Add(ccUser.Email.Trim());
                }
            }

            // Remove duplicate email addresses
            ccEmails = ccEmails
                .Where(email => !string.IsNullOrWhiteSpace(email))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            // Send notification to StepOrder 3 AssignedTo user.
            var request = new EmailRequest
            {
                To = approverUser.Email,
                Subject = "CR Management System | UAT Link Uploaded",
                TemplateName = "TesterAssignment",
                ccEmailsModel = ccEmails,
                Model = crId,
                CrModel = cr
            };

            await _emailService.SendAsync(request);
            //InsertEmailNotification(
            //    crId, approverUserId, GetStepIdByOrder(3),
            //    approverUser.Email, "TesterAssignment");

            return true;
        }

        public async Task<bool> ReturnToQAAsync(int crId, string reason, string empNo)
        {
            var relatedAuditBefore = CaptureRelatedAuditSnapshot(crId);
            if (crId <= 0)
                throw new ArgumentException("Invalid Change Request.");
            if (string.IsNullOrWhiteSpace(reason))
                throw new ArgumentException("Please provide a reason for returning the Change Request to QA.");
            if (string.IsNullOrWhiteSpace(empNo))
                throw new ArgumentException("The logged-in user could not be determined.");

            reason = reason.Trim();

            // ---- 1. Resolve the status and the Testing step by NAME ----
            const string getStatusIdSql = @"
                SELECT TOP 1 StatusID
                FROM [CRManagementDB].[dbo].[CRStatus]
                WHERE StatusName = @StatusName AND Active = 1";

            var statusIdObj = _connectionService.ExecuteScalar(getStatusIdSql, new { StatusName = "DevReturn" });

            if (statusIdObj == null || statusIdObj == DBNull.Value)
                throw new InvalidOperationException("Status 'DevReturn' was not found or is inactive in CRStatus table.");

            int qaReadyStatusId = Convert.ToInt32(statusIdObj);

            const string getStepIdSql = @"
                SELECT TOP 1 StepID
                FROM [CRManagementDB].[dbo].[WorkflowStep]
                WHERE StepName = @StepName
                  AND Active = 1
                ORDER BY StepOrder ASC";

            var testingStepIdObj = _connectionService.ExecuteScalar(getStepIdSql, new { StepName = "Testing" });

            if (testingStepIdObj == null || testingStepIdObj == DBNull.Value)
                throw new InvalidOperationException("Workflow step 'Testing' was not found or is inactive.");

            int testingStepId = Convert.ToInt32(testingStepIdObj);

            // ---- 2. The logged-in user's pending Division Head Approval row (matched by step NAME).
            //         Its AssignedBy is the QA user who passed the test. ----
            const string findPendingSql = @"
                SELECT TOP 1 a.ApprovalID, a.AssignedBy
                FROM [CRManagementDB].[dbo].[Approval] a
                INNER JOIN [CRManagementDB].[dbo].[WorkflowStep] ws ON ws.StepID = a.StepID
                WHERE a.CRID = @CRID
                  AND ws.StepName = @StepName
                  AND a.IsApproved IS NULL
                  AND a.Active = 1
                  AND (   a.AssignedTo = @AssignedTo
                       OR a.AssignedTo LIKE @AssignedTo + ' - %'
                       OR a.AssignedTo LIKE '%\' + @AssignedTo)
                ORDER BY a.ApprovalID DESC";

            var findParams = new DynamicParameters();
            findParams.Add("@CRID", crId);
            findParams.Add("@StepName", "Division Head Approval");
            findParams.Add("@AssignedTo", empNo);

            var pendingTable = _connectionService.ReturnWithPara(findPendingSql, findParams);

            if (pendingTable == null || pendingTable.Rows.Count == 0)
                throw new InvalidOperationException(
                    $"No pending Division Head Approval row found for CR {crId} and user {empNo}.");

            int pendingApprovalId = Convert.ToInt32(pendingTable.Rows[0]["ApprovalID"]);
            string qaUser = Convert.ToString(pendingTable.Rows[0]["AssignedBy"]);

            if (string.IsNullOrWhiteSpace(qaUser))
                throw new InvalidOperationException($"The QA user for CR {crId} could not be determined.");

            // ---- 3. Update the CR status ----
            const string updateStatusSql = @"
                UPDATE ChangeRequest
                SET StatusID = @StatusID
                WHERE CRID = @CRID
                  AND Active = 1";

            var statusParams = new DynamicParameters();
            statusParams.Add("@StatusID", qaReadyStatusId);
            statusParams.Add("@CRID", crId);

            int statusRows = await Task.Run(() => _connectionService.ExecuteWithPara(updateStatusSql, statusParams));

            if (statusRows <= 0)
            {
                WriteRelatedTableAuditChanges(relatedAuditBefore, crId, empNo, "ReturnToQA");
                return false;
            }

            // ---- 4. Close the division head's pending row as returned (reason in Comments) ----
            const string closeRowSql = @"
                UPDATE Approval
                SET IsApproved   = 0,
                    Decision     = @Decision,
                    Comments     = @Comments,
                    ApprovalDate = @ApprovalDate
                WHERE ApprovalID = @ApprovalID";

            var closeParams = new DynamicParameters();
            closeParams.Add("@Decision", "Returned to QA");
            closeParams.Add("@Comments", reason);
            closeParams.Add("@ApprovalDate", DateTime.Now);
            closeParams.Add("@ApprovalID", pendingApprovalId);

            await Task.Run(() => _connectionService.ExecuteWithPara(closeRowSql, closeParams));

            // ---- 5. Close any old pending "Testing" rows (QA already finished that test),
            //         then create a fresh pending one for the retest ----
            const string closeOldTestingSql = @"
                UPDATE Approval
                SET IsApproved   = 1,
                    ApprovalDate = @ApprovalDate
                WHERE CRID = @CRID
                  AND StepID = @StepID
                  AND IsApproved IS NULL
                  AND Active = 1";

            var closeOldParams = new DynamicParameters();
            closeOldParams.Add("@CRID", crId);
            closeOldParams.Add("@StepID", testingStepId);
            closeOldParams.Add("@ApprovalDate", DateTime.Now);

            await Task.Run(() => _connectionService.ExecuteWithPara(closeOldTestingSql, closeOldParams));

            const string insertApprovalSql = @"
                INSERT INTO Approval
                    (CRID, StepID, AssignedBy, AssignedTo, AssignedDate, Active)
                VALUES
                    (@CRID, @StepID, @AssignedBy, @AssignedTo, @AssignedDate, @Active)";

            var insertApprovalParams = new DynamicParameters();
            insertApprovalParams.Add("@CRID", crId);
            insertApprovalParams.Add("@StepID", testingStepId);
            insertApprovalParams.Add("@AssignedBy", empNo);
            insertApprovalParams.Add("@AssignedTo", qaUser);
            insertApprovalParams.Add("@AssignedDate", DateTime.Now);
            insertApprovalParams.Add("@Active", true);

            int approvalRows = await Task.Run(() => _connectionService.ExecuteWithPara(insertApprovalSql, insertApprovalParams));

            if (approvalRows <= 0)
            {
                WriteRelatedTableAuditChanges(relatedAuditBefore, crId, empNo, "ReturnToQA");
                return false;
            }

            // ---- 6. New Testing record for the retest: next cycle, same UAT link, no result yet ----
            // 8 columns -> 8 values (the column order below must match the value order)
            const string insertTestingSql = @"
                INSERT INTO [CRManagementDB].[dbo].[Testing]
                    (CRID, TestCycleNumber, TestResult, UATLink, TestingDate, Active, IsPassed, ReturnedFrom)
                SELECT
                    @CRID,                                   -- CRID
                    ISNULL(MAX(TestCycleNumber), 0) + 1,     -- TestCycleNumber
                    NULL,                                    -- TestResult
                    (SELECT TOP 1 UATLink
                     FROM [CRManagementDB].[dbo].[Testing]
                     WHERE CRID = @CRID
                     ORDER BY TestCycleNumber DESC),         -- UATLink
                    NULL,                                    -- TestingDate
                    1,                                       -- Active
                    NULL,                                    -- IsPassed
                    NULL                                     -- ReturnedFrom
                FROM [CRManagementDB].[dbo].[Testing]
                WHERE CRID = @CRID";

            var testingParams = new DynamicParameters();
            testingParams.Add("@CRID", crId);

            int testingRows = await Task.Run(() => _connectionService.ExecuteWithPara(insertTestingSql, testingParams));

            WriteRelatedTableAuditChanges(relatedAuditBefore, crId, empNo, "ReturnToQA");
            return testingRows > 0;
        }

        public async Task<bool> FinalApproval(int crId, string empNo)
        {
            if (crId <= 0)
                throw new ArgumentException("Invalid Change Request.");

            if (string.IsNullOrWhiteSpace(empNo))
                throw new ArgumentException("Employee number is required.");

            empNo = empNo.Trim();

            var relatedAuditBefore = CaptureRelatedAuditSnapshot(crId);

            const string sql = @"
                SET NOCOUNT ON;

                DECLARE @WorkflowID INT = (
                    SELECT TOP 1 WorkflowID
                    FROM [CRManagementDB].[dbo].[Workflow]
                    WHERE WorkflowName = 'Development CR Workflow'
                      AND Active = 1
                );

                DECLARE @FinalApprovalStepID INT = (
                    SELECT TOP 1 StepID
                    FROM [CRManagementDB].[dbo].[WorkflowStep]
                    WHERE StepOrder = 9
                      AND WorkflowID = @WorkflowID
                      AND Active = 1
                );

                DECLARE @DevDocStepID INT = (
                    SELECT TOP 1 StepID
                    FROM [CRManagementDB].[dbo].[WorkflowStep]
                    WHERE StepOrder = 7
                      AND WorkflowID = @WorkflowID
                      AND Active = 1
                );

                DECLARE @ReleaseClosureStepID INT = (
                    SELECT TOP 1 StepID
                    FROM [CRManagementDB].[dbo].[WorkflowStep]
                    WHERE StepOrder = 10
                      AND WorkflowID = @WorkflowID
                      AND Active = 1
                );

                DECLARE @FinalApprovedStatusID INT = (
                    SELECT TOP 1 StatusID
                    FROM [CRManagementDB].[dbo].[CRStatus]
                    WHERE StatusName = 'FinalApproved'
                      AND Active = 1
                );

                IF @WorkflowID IS NULL
                   OR @FinalApprovalStepID IS NULL
                   OR @DevDocStepID IS NULL
                   OR @ReleaseClosureStepID IS NULL
                   OR @FinalApprovedStatusID IS NULL
                BEGIN
                    SELECT CAST(0 AS BIT);
                    RETURN;
                END;

                DECLARE @ApprovalID INT = (
                    SELECT TOP 1 ApprovalID
                    FROM [CRManagementDB].[dbo].[Approval]
                    WHERE CRID = @CRID
                      AND StepID = @FinalApprovalStepID
                      AND Active = 1
                      AND IsApproved IS NULL
                      AND (Decision IS NULL OR Decision = '' OR Decision = 'Pending')
                      AND (
                            AssignedTo = @EmpNo
                            OR AssignedTo LIKE @EmpNo + ' - %'
                            OR AssignedTo LIKE '%\' + @EmpNo
                      )
                    ORDER BY ApprovalID DESC
                );

                IF @ApprovalID IS NULL
                BEGIN
                    SELECT CAST(0 AS BIT);
                    RETURN;
                END;

                DECLARE @ReleaseClosureUser NVARCHAR(200) = (
                    SELECT TOP 1 AssignedTo
                    FROM [CRManagementDB].[dbo].[Approval]
                    WHERE CRID = @CRID
                      AND StepID = @DevDocStepID
                      AND Active = 1
                    ORDER BY ApprovalID ASC
                );

                IF @ReleaseClosureUser IS NULL
                BEGIN
                    SELECT CAST(0 AS BIT);
                    RETURN;
                END;

                BEGIN TRY
                    BEGIN TRANSACTION;

                    UPDATE [CRManagementDB].[dbo].[Approval]
                    SET IsApproved = 1,
                        Decision = 'Final Approved',
                        ApprovalDate = @Now
                    WHERE ApprovalID = @ApprovalID
                      AND Active = 1
                      AND IsApproved IS NULL;

                    IF @@ROWCOUNT = 0
                    BEGIN
                        ROLLBACK TRANSACTION;
                        SELECT CAST(0 AS BIT);
                        RETURN;
                    END;

                    UPDATE [CRManagementDB].[dbo].[ChangeRequest]
                    SET StatusID = @FinalApprovedStatusID
                    WHERE CRID = @CRID
                      AND Active = 1;

                    IF @@ROWCOUNT = 0
                    BEGIN
                        ROLLBACK TRANSACTION;
                        SELECT CAST(0 AS BIT);
                        RETURN;
                    END;

                    IF NOT EXISTS (
                        SELECT 1
                        FROM [CRManagementDB].[dbo].[Approval]
                        WHERE CRID = @CRID
                          AND StepID = @ReleaseClosureStepID
                          AND AssignedTo = @ReleaseClosureUser
                          AND Active = 1
                          AND IsApproved IS NULL
                    )
                    BEGIN
                        INSERT INTO [CRManagementDB].[dbo].[Approval]
                            (CRID, StepID, AssignedBy, AssignedTo, AssignedDate, Active)
                        VALUES
                            (@CRID, @ReleaseClosureStepID, @EmpNo,
                             @ReleaseClosureUser, @Now, 1);
                    END;

                    COMMIT TRANSACTION;

                    SELECT CAST(1 AS BIT);
                END TRY
                BEGIN CATCH
                    IF @@TRANCOUNT > 0
                        ROLLBACK TRANSACTION;

                    THROW;
                END CATCH;";

            var parameters = new DynamicParameters();
            parameters.Add("@CRID", crId);
            parameters.Add("@EmpNo", empNo);
            parameters.Add("@Now", DateTime.Now);

            var success = _connectionService.ExecuteScalar(sql, parameters);

            bool finalApprovalResult =
                success != null &&
                success != DBNull.Value &&
                Convert.ToBoolean(success);

            if (!finalApprovalResult)
                return false;

            // Audit after successful database operation.
            WriteRelatedTableAuditChanges(
                relatedAuditBefore,
                crId,
                empNo,
                "FinalApproval"
            );

            // Get the Change Request.
            var cr = GetChangeRequest(crId);

            if (cr == null)
                throw new Exception("Change Request details could not be retrieved.");

            // Get StepOrder 10 AssignedTo user.
            const string getReleaseClosureUserSql = @"
                SELECT TOP 1 A.AssignedTo
                FROM [CRManagementDB].[dbo].[Approval] A
                INNER JOIN [CRManagementDB].[dbo].[WorkflowStep] WS
                    ON A.StepID = WS.StepID
                INNER JOIN [CRManagementDB].[dbo].[Workflow] W
                    ON WS.WorkflowID = W.WorkflowID
                WHERE A.CRID = @CRID
                  AND WS.StepOrder = 10
                  AND W.WorkflowName = 'Development CR Workflow'
                  AND A.Active = 1
                ORDER BY A.ApprovalID DESC;";

            var userParameters = new DynamicParameters();
            userParameters.Add("@CRID", crId);

            var userResult = _connectionService.ExecuteScalar(
                getReleaseClosureUserSql,
                userParameters
            );

            string releaseClosureEmpId = userResult?.ToString()?.Trim();

            if (string.IsNullOrWhiteSpace(releaseClosureEmpId))
                throw new Exception("Release Closure assigned user could not be found.");

            var assignToUser = GetUser(releaseClosureEmpId);

            if (assignToUser == null)
                throw new Exception("Release Closure assigned user details could not be found.");

            // Both properties use StepOrder 10 AssignedTo.
            cr.RequestedBy = assignToUser.FullName;
            cr.ApproverUserName = assignToUser.FullName;

            // Get CC users: Step 1 AssignedBy, Step 1 AssignedTo, Step 9 AssignedTo
            const string getCcUsersSql = @"
                SELECT
                    WS.StepOrder,
                    A.AssignedBy,
                    A.AssignedTo
                FROM [CRManagementDB].[dbo].[Approval] A
                INNER JOIN [CRManagementDB].[dbo].[WorkflowStep] WS
                    ON WS.StepID = A.StepID
                INNER JOIN [CRManagementDB].[dbo].[Workflow] W
                    ON W.WorkflowID = WS.WorkflowID
                WHERE A.CRID = @CRID
                  AND WS.StepOrder IN (1, 9)
                  AND WS.Active = 1
                  AND W.WorkflowName = 'Development CR Workflow'
                  AND W.Active = 1
                  AND A.Active = 1
                ORDER BY A.ApprovalID DESC;";

            var ccParams = new DynamicParameters();
            ccParams.Add("@CRID", crId);

            var ccUsersTable = _connectionService.ReturnWithPara(
                getCcUsersSql,
                ccParams);

            var ccEmployeeIds = new HashSet<string>(
                StringComparer.OrdinalIgnoreCase);

            if (ccUsersTable != null)
            {
                foreach (DataRow row in ccUsersTable.Rows)
                {
                    int stepOrder = Convert.ToInt32(row["StepOrder"]);

                    string assignedBy = row["AssignedBy"]?.ToString()?.Trim();
                    string assignedTo = row["AssignedTo"]?.ToString()?.Trim();

                    // StepOrder 1 - AssignedBy
                    if (stepOrder == 1 &&
                        !string.IsNullOrWhiteSpace(assignedBy))
                    {
                        ccEmployeeIds.Add(assignedBy);
                    }

                    // StepOrder 1 and 9 - AssignedTo
                    if ((stepOrder == 1 || stepOrder == 9) &&
                        !string.IsNullOrWhiteSpace(assignedTo))
                    {
                        ccEmployeeIds.Add(assignedTo);
                    }
                }
            }

            // Prepare CC email list
            List<string> ccEmails = new List<string>
            {
                "dilushac@vallibelfinance.com",
                "nipunish@vallibelfinance.com"
            };

            // Resolve employee IDs to email addresses
            foreach (string employeeId in ccEmployeeIds)
            {
                var ccUser = GetUser(employeeId);

                if (ccUser != null &&
                    !string.IsNullOrWhiteSpace(ccUser.Email))
                {
                    ccEmails.Add(ccUser.Email.Trim());
                }
            }

            // Remove duplicate email addresses
            ccEmails = ccEmails
                .Where(email => !string.IsNullOrWhiteSpace(email))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            var emailRequest = new EmailRequest
            {
                To = assignToUser.Email,
                Subject = "CR Management System | Release Closure Required",
                TemplateName = "ApprovalForLive",
                ccEmailsModel = ccEmails,
                Model = crId,
                CrModel = cr
            };

            await _emailService.SendAsync(emailRequest);
            //InsertEmailNotification(
            //    crId, empNo, GetStepIdByOrder(9),
            //    assignToUser.Email, "FinalApproval");

            return true;
        }

        public async Task<bool> SubmitLiveLink(int crId, string liveLink, string empNo)
        {
            if (crId <= 0)
                throw new ArgumentException("Invalid Change Request.");

            liveLink = (liveLink ?? string.Empty).Trim();

            if (string.IsNullOrWhiteSpace(liveLink))
                throw new ArgumentException("Live link is required.");

            if (!Uri.TryCreate(liveLink, UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttp &&
                 uri.Scheme != Uri.UriSchemeHttps))
            {
                throw new ArgumentException("Live link must be a valid http/https URL.");
            }

            if (string.IsNullOrWhiteSpace(empNo))
                throw new ArgumentException("Employee number is required.");

            empNo = empNo.Trim();

            var relatedAuditBefore = CaptureRelatedAuditSnapshot(crId);

            const string sql = @"
                SET NOCOUNT ON;

                DECLARE @WorkflowID INT = (
                    SELECT TOP 1 WorkflowID
                    FROM [CRManagementDB].[dbo].[Workflow]
                    WHERE WorkflowName = 'Development CR Workflow'
                      AND Active = 1
                );

                DECLARE @ReleaseClosureStepID INT = (
                    SELECT TOP 1 StepID
                    FROM [CRManagementDB].[dbo].[WorkflowStep]
                    WHERE StepOrder = 10
                      AND WorkflowID = @WorkflowID
                      AND Active = 1
                );

                DECLARE @DeployedStatusID INT = (
                    SELECT TOP 1 StatusID
                    FROM [CRManagementDB].[dbo].[CRStatus]
                    WHERE StatusName = 'Deployed'
                      AND Active = 1
                );

                IF @WorkflowID IS NULL
                   OR @ReleaseClosureStepID IS NULL
                   OR @DeployedStatusID IS NULL
                BEGIN
                    SELECT CAST(0 AS BIT);
                    RETURN;
                END;

                DECLARE @ApprovalID INT = (
                    SELECT TOP 1 ApprovalID
                    FROM [CRManagementDB].[dbo].[Approval]
                    WHERE CRID = @CRID
                      AND StepID = @ReleaseClosureStepID
                      AND Active = 1
                      AND IsApproved IS NULL
                      AND (Decision IS NULL OR Decision = '' OR Decision = 'Pending')
                      AND (
                            AssignedTo = @EmpNo
                            OR AssignedTo LIKE @EmpNo + ' - %'
                            OR AssignedTo LIKE '%\' + @EmpNo
                      )
                    ORDER BY ApprovalID DESC
                );

                IF @ApprovalID IS NULL
                BEGIN
                    SELECT CAST(0 AS BIT);
                    RETURN;
                END;

                BEGIN TRY
                    BEGIN TRANSACTION;

                    DECLARE @DeploymentID INT = (
                        SELECT TOP 1 DeploymentID
                        FROM [CRManagementDB].[dbo].[Deployment]
                        WHERE CRID = @CRID
                          AND Active = 1
                        ORDER BY DeploymentID DESC
                    );

                    IF @DeploymentID IS NOT NULL
                    BEGIN
                        UPDATE [CRManagementDB].[dbo].[Deployment]
                        SET LiveLink = @LiveLink,
                            DeploymentDate = @Now,
                            DeploymentStatus = 'Deployed'
                        WHERE DeploymentID = @DeploymentID;
                    END
                    ELSE
                    BEGIN
                        INSERT INTO [CRManagementDB].[dbo].[Deployment]
                            (CRID, LiveLink, DeploymentDate, DeploymentStatus, Active)
                        VALUES
                            (@CRID, @LiveLink, @Now, 'Deployed', 1);
                    END;

                    UPDATE [CRManagementDB].[dbo].[Approval]
                    SET IsApproved = 1,
                        Decision = 'Approved',
                        ApprovalDate = @Now
                    WHERE ApprovalID = @ApprovalID
                      AND Active = 1
                      AND IsApproved IS NULL;

                    IF @@ROWCOUNT = 0
                    BEGIN
                        ROLLBACK TRANSACTION;
                        SELECT CAST(0 AS BIT);
                        RETURN;
                    END;

                    UPDATE [CRManagementDB].[dbo].[ChangeRequest]
                    SET StatusID = @DeployedStatusID
                    WHERE CRID = @CRID
                      AND Active = 1;

                    IF @@ROWCOUNT = 0
                    BEGIN
                        ROLLBACK TRANSACTION;
                        SELECT CAST(0 AS BIT);
                        RETURN;
                    END;

                    COMMIT TRANSACTION;

                    SELECT CAST(1 AS BIT);
                END TRY
                BEGIN CATCH
                    IF @@TRANCOUNT > 0
                        ROLLBACK TRANSACTION;

                    THROW;
                END CATCH;";

            var parameters = new DynamicParameters();
            parameters.Add("@CRID", crId);
            parameters.Add("@EmpNo", empNo);
            parameters.Add("@LiveLink", liveLink);
            parameters.Add("@Now", DateTime.Now);

            var success = _connectionService.ExecuteScalar(sql, parameters);

            bool submitLiveLinkResult =
                success != null &&
                success != DBNull.Value &&
                Convert.ToBoolean(success);

            if (!submitLiveLinkResult)
                return false;

            // Write audit after successful database operation.
            WriteRelatedTableAuditChanges(
                relatedAuditBefore,
                crId,
                empNo,
                "SubmitLiveLink"
            );

            var cr = GetChangeRequest(crId);

            if (cr == null)
                throw new Exception("Change Request details could not be retrieved.");

            // Helper to clean employee IDs.
            static string CleanEmployeeId(string value)
            {
                value = (value ?? string.Empty).Trim();

                int slashIndex = value.LastIndexOf('\\');

                if (slashIndex >= 0)
                    value = value.Substring(slashIndex + 1);

                int separatorIndex = value.IndexOf(
                    " - ",
                    StringComparison.Ordinal
                );

                if (separatorIndex >= 0)
                    value = value.Substring(0, separatorIndex);

                return value.Trim();
            }

            // Get StepOrder 10 AssignedTo user.
            const string requestedBySql = @"
                SELECT TOP 1 A.AssignedTo
                FROM [CRManagementDB].[dbo].[Approval] A
                INNER JOIN [CRManagementDB].[dbo].[WorkflowStep] WS
                    ON A.StepID = WS.StepID
                INNER JOIN [CRManagementDB].[dbo].[Workflow] W
                    ON WS.WorkflowID = W.WorkflowID
                WHERE A.CRID = @CRID
                  AND WS.StepOrder = 10
                  AND W.WorkflowName = 'Development CR Workflow'
                  AND A.Active = 1
                ORDER BY A.ApprovalID DESC;";

            var requestedByParameters = new DynamicParameters();
            requestedByParameters.Add("@CRID", crId);

            var requestedByResult = _connectionService.ExecuteScalar(
                requestedBySql,
                requestedByParameters
            );

            string requestedByEmpId = CleanEmployeeId(
                requestedByResult?.ToString() ?? string.Empty
            );

            if (string.IsNullOrWhiteSpace(requestedByEmpId))
                throw new Exception("StepOrder 10 assigned user could not be found.");

            var requestedByUser = GetUser(requestedByEmpId);

            if (requestedByUser == null)
                throw new Exception("StepOrder 10 user details could not be found.");

            // Get all AssignedTo users from StepOrders 1 to 10.
            const string assignedUsersSql = @"
                SELECT DISTINCT A.AssignedTo
                FROM [CRManagementDB].[dbo].[Approval] A
                INNER JOIN [CRManagementDB].[dbo].[WorkflowStep] WS
                    ON A.StepID = WS.StepID
                INNER JOIN [CRManagementDB].[dbo].[Workflow] W
                    ON WS.WorkflowID = W.WorkflowID
                WHERE A.CRID = @CRID
                  AND WS.StepOrder BETWEEN 1 AND 10
                  AND WS.Active = 1
                  AND W.WorkflowName = 'Development CR Workflow'
                  AND W.Active = 1
                  AND A.Active = 1
                  AND A.AssignedTo IS NOT NULL
                  AND LTRIM(RTRIM(A.AssignedTo)) <> '';";

            var assignedUsersParameters = new DynamicParameters();
            assignedUsersParameters.Add("@CRID", crId);

            var assignedUsersTable = _connectionService.ReturnWithPara(
                assignedUsersSql,
                assignedUsersParameters
            );

            var recipientEmails = new HashSet<string>(
                StringComparer.OrdinalIgnoreCase
            );

            var recipientNames = new List<string>();

            if (assignedUsersTable != null &&
                assignedUsersTable.Rows.Count > 0)
            {
                foreach (DataRow row in assignedUsersTable.Rows)
                {
                    string assignedEmpId = CleanEmployeeId(
                        row["AssignedTo"]?.ToString() ?? string.Empty
                    );

                    if (string.IsNullOrWhiteSpace(assignedEmpId))
                        continue;

                    var assignToUser = GetUser(assignedEmpId);

                    if (assignToUser == null)
                        continue;

                    if (!string.IsNullOrWhiteSpace(assignToUser.FullName) &&
                        !recipientNames.Contains(
                            assignToUser.FullName,
                            StringComparer.OrdinalIgnoreCase))
                    {
                        recipientNames.Add(assignToUser.FullName);
                    }

                    if (!string.IsNullOrWhiteSpace(assignToUser.Email))
                    {
                        recipientEmails.Add(assignToUser.Email.Trim());
                    }
                }
            }

            if (recipientEmails.Count == 0)
            {
                throw new Exception(
                    "No valid email recipients were found for workflow StepOrders 1 to 10."
                );
            }

            // Set email model values.
            cr.RequestedBy = requestedByUser.FullName;
            cr.ApproverUserName = string.Join(", ", recipientNames);

            // Send email to all workflow users. No CC.
            var emailRequest = new EmailRequest
            {
                To = string.Join(",", recipientEmails),
                Subject = "CR Management System | Change Request Successfully Deployed",
                TemplateName = "ReleaseClosure",
                ccEmailsModel = new List<string>(),
                Model = crId,
                CrModel = cr
            };

            await _emailService.SendAsync(emailRequest);

            return true;
        }
        public async Task<DashboardMetrics> GetDashboardMetricsAsync()
        {
            const string sql = @"
                SELECT
                    COUNT(*) AS TotalCRs,
                    SUM(CASE WHEN s.StatusName IN ('Deployed', 'Released') THEN 1 ELSE 0 END) AS DeployedCRs,
                    SUM(CASE WHEN s.StatusName IN ('Rejected', 'TestingRejected', 'FinalRejected', 'SecurityRejected') THEN 1 ELSE 0 END) AS RejectedCRs,
                    SUM(CASE WHEN s.StatusName NOT IN ('Deployed', 'Released', 'Rejected', 'TestingRejected', 'FinalRejected', 'SecurityRejected')
                              OR s.StatusName IS NULL THEN 1 ELSE 0 END) AS InProgressCRs
                FROM [CRManagementDB].[dbo].[ChangeRequest] cr
                LEFT JOIN [CRManagementDB].[dbo].[CRStatus] s ON s.StatusID = cr.StatusID
                WHERE cr.Active = 1";

            var table = _connectionService.ReturnWithPara(sql, null);

            if (table == null || table.Rows.Count == 0)
            {
                return new DashboardMetrics();
            }

            var row = table.Rows[0];

            int SafeInt(object val) => val == null || val == DBNull.Value ? 0 : Convert.ToInt32(val);

            return await Task.FromResult(new DashboardMetrics
            {
                TotalCRs = SafeInt(row["TotalCRs"]),
                InProgressCRs = SafeInt(row["InProgressCRs"]),
                DeployedCRs = SafeInt(row["DeployedCRs"]),
                RejectedCRs = SafeInt(row["RejectedCRs"])
            });
        }

        public async Task<IEnumerable<DashboardMetrics>> GetSubmissionTrendAsync(string period)
        {
            period = (period ?? "month").Trim().ToLowerInvariant();

            return period switch
            {
                "week" => await GetWeeklyTrendAsync(),
                "year" => await GetYearlyTrendAsync(),
                _ => await GetMonthlyTrendAsync()
            };
        }

        // Last 8 weeks (Mon-Sun buckets), including the current week
        private async Task<IEnumerable<DashboardMetrics>> GetWeeklyTrendAsync()
        {
            const string sql = @"
                SELECT
                    DATEADD(WEEK, DATEDIFF(WEEK, 0, cr.RequestedDate), 0) AS WeekStart,
                    COUNT(*) AS Cnt
                FROM [CRManagementDB].[dbo].[ChangeRequest] cr
                WHERE cr.Active = 1
                  AND cr.RequestedDate >= DATEADD(WEEK, -7, DATEADD(WEEK, DATEDIFF(WEEK, 0, GETDATE()), 0))
                GROUP BY DATEADD(WEEK, DATEDIFF(WEEK, 0, cr.RequestedDate), 0)
                ORDER BY WeekStart";

            var table = _connectionService.ReturnWithPara(sql, null);

            var counts = (table?.AsEnumerable() ?? Enumerable.Empty<DataRow>())
                .ToDictionary(
                    r => r.Field<DateTime>("WeekStart").Date,
                    r => Convert.ToInt32(r["Cnt"]));

            // Build the 8 week-start dates (Monday-based) ending with the current week
            var today = DateTime.Today;
            int diffToMonday = ((int)today.DayOfWeek + 6) % 7; // Mon=0 ... Sun=6
            var currentWeekStart = today.AddDays(-diffToMonday);

            var result = new List<DashboardMetrics>();
            for (int i = 7; i >= 0; i--)
            {
                var weekStart = currentWeekStart.AddDays(-7 * i);
                counts.TryGetValue(weekStart, out var cnt);

                result.Add(new DashboardMetrics
                {
                    Label = weekStart.ToString("MMM dd"),
                    Count = cnt
                });
            }

            return await Task.FromResult(result);
        }

        // Jan-Dec of the current year
        private async Task<IEnumerable<DashboardMetrics>> GetMonthlyTrendAsync()
        {
            const string sql = @"
                SELECT
                    MONTH(cr.RequestedDate) AS MonthNum,
                    COUNT(*) AS Cnt
                FROM [CRManagementDB].[dbo].[ChangeRequest] cr
                WHERE cr.Active = 1
                  AND YEAR(cr.RequestedDate) = YEAR(GETDATE())
                GROUP BY MONTH(cr.RequestedDate)";

            var table = _connectionService.ReturnWithPara(sql, null);

            var counts = (table?.AsEnumerable() ?? Enumerable.Empty<DataRow>())
                .ToDictionary(
                    r => Convert.ToInt32(r["MonthNum"]),
                    r => Convert.ToInt32(r["Cnt"]));

            var monthNames = new[] { "Jan", "Feb", "Mar", "Apr", "May", "Jun", "Jul", "Aug", "Sep", "Oct", "Nov", "Dec" };

            var result = new List<DashboardMetrics>();
            for (int m = 1; m <= 12; m++)
            {
                counts.TryGetValue(m, out var cnt);
                result.Add(new DashboardMetrics
                {
                    Label = monthNames[m - 1],
                    Count = cnt
                });
            }

            return await Task.FromResult(result);
        }

        // Last 6 years including the current year
        private async Task<IEnumerable<DashboardMetrics>> GetYearlyTrendAsync()
        {
            const string sql = @"
                SELECT
                    YEAR(cr.RequestedDate) AS Yr,
                    COUNT(*) AS Cnt
                FROM [CRManagementDB].[dbo].[ChangeRequest] cr
                WHERE cr.Active = 1
                  AND YEAR(cr.RequestedDate) >= YEAR(GETDATE()) - 5
                GROUP BY YEAR(cr.RequestedDate)";

            var table = _connectionService.ReturnWithPara(sql, null);

            var counts = (table?.AsEnumerable() ?? Enumerable.Empty<DataRow>())
                .ToDictionary(
                    r => Convert.ToInt32(r["Yr"]),
                    r => Convert.ToInt32(r["Cnt"]));

            int currentYear = DateTime.Today.Year;
            var result = new List<DashboardMetrics>();
            for (int y = currentYear - 5; y <= currentYear; y++)
            {
                counts.TryGetValue(y, out var cnt);
                result.Add(new DashboardMetrics
                {
                    Label = y.ToString(),
                    Count = cnt
                });
            }

            return await Task.FromResult(result);
        }

        public Task<List<PendingApprovalViewModel>> GetCrIdsPendingApprovalForUserAsync(string empNo)
        {
            if (string.IsNullOrWhiteSpace(empNo))
            {
                return Task.FromResult(new List<PendingApprovalViewModel>());
            }

            const string sql = @"
                                WITH ApprovalCTE AS
                                (
                                    SELECT
                                        AP.ApprovalID,
                                        AP.CRID,
                                        WS.StepName,
                                        AP.IsApproved,
                                        ROW_NUMBER() OVER (
                                            PARTITION BY AP.CRID
                                            ORDER BY AP.ApprovalID DESC
                                        ) AS RowNum
                                    FROM [CRManagementDB].[dbo].[Approval] AS AP
                                    LEFT JOIN [CRManagementDB].[dbo].[WorkflowStep] AS WS
                                        ON WS.StepID = AP.StepID
                                    WHERE AP.AssignedTo = @EmpNo
                                      AND AP.IsApproved IS NULL
                                      AND AP.Active = 1
                                )
                                SELECT
                                    ApprovalID,
                                    CRID,
                                    StepName,
                                    IsApproved
                                FROM ApprovalCTE
                                WHERE RowNum = 1;";

            var result = _connectionService.Query<PendingApprovalViewModel>(
                sql,
                new { EmpNo = empNo }
            );

            return Task.FromResult(result?.ToList() ?? new List<PendingApprovalViewModel>());
        }

        public Task<List<PendingApprovalViewModel>> GetCRPendingApprovals(int CRID)
        {


            const string sql = @"
                                SELECT DISTINCT AP.ApprovalID,AP.CRID,WS.StepName,AP.IsApproved FROM [CRManagementDB].[dbo].[Approval] AS AP
                                    LEFT JOIN [dbo].[WorkflowStep] AS WS ON WS.StepID = AP.StepID
                                WHERE AP.CRID = @CRID
                                  AND AP.IsApproved IS NULL
                                  AND AP.Active = 1;";

            var result = _connectionService.Query<PendingApprovalViewModel>(
                sql,
                new { CRID = CRID }
            );

            return Task.FromResult(result?.ToList() ?? new List<PendingApprovalViewModel>());
        }

        public async Task<(UserIdentity Requester, UserIdentity Implementer, UserIdentity DeptHeadApprover, UserIdentity SecurityOfficer, UserIdentity Tester)>
            GetCRFormIdentitiesAsync(ChangeRequest cr)
        {
            if (cr == null)
                throw new ArgumentException("Invalid Change Request.");

            const string getRawRequesterSql = @"
                SELECT RequesterUserName
                FROM [CRManagementDB].[dbo].[ChangeRequest]
                WHERE CRID = @CRID";

            var rawRequesterObj = _connectionService.ExecuteScalar(getRawRequesterSql, new { CRID = cr.CRID });
            var rawRequester = rawRequesterObj != null && rawRequesterObj != DBNull.Value
                ? rawRequesterObj.ToString()
                : null;

            // Keep the whole step row (not just AssignedTo) so ApprovalDate / IsApproved / Decision
            // can be read off it below.
            var devDocStep = cr.StepAssignments?
                .FirstOrDefault(s => string.Equals(
                    (s.StepName ?? "").Replace(" ", ""),
                    "DeveloperDocumentation",
                    StringComparison.OrdinalIgnoreCase));

            var deptHeadStep = cr.StepAssignments?
                .FirstOrDefault(s => string.Equals(
                    (s.StepName ?? "").Replace(" ", ""),
                    "DivisionHeadApproval",
                    StringComparison.OrdinalIgnoreCase));

            var securityStep = cr.StepAssignments?
                .FirstOrDefault(s => string.Equals(
                    (s.StepName ?? "").Replace(" ", ""),
                    "Security",
                    StringComparison.OrdinalIgnoreCase));

            // Most recent Testing step row — mirrors ROW_NUMBER()/ORDER BY ApprovalID DESC
            // pattern used elsewhere for "latest" assignment on a given step.
            var testerStep = cr.StepAssignments?
                .Where(s => string.Equals(
                    (s.StepName ?? "").Replace(" ", ""),
                    "Testing",
                    StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(s => s.AssignedDate)
                .FirstOrDefault();

            var devDocAssignee = devDocStep?.AssignedTo;
            var deptHeadAssignee = deptHeadStep?.AssignedTo;
            var securityAssignee = securityStep?.AssignedTo;
            var testerAssignee = testerStep?.AssignedTo;

            var userNames = new[] { rawRequester, devDocAssignee, deptHeadAssignee, securityAssignee, testerAssignee }
                .Where(u => !string.IsNullOrWhiteSpace(u))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            var identities = new Dictionary<string, UserIdentity>(StringComparer.OrdinalIgnoreCase);

            if (userNames.Any())
            {
                const string usersQuery = @"
                    SELECT
                        u.UserName,
                        u.FirstName,
                        u.LastName,
                        des.DesignationName,
                        dept.DepartmentName
                    FROM [UserManagementRevamp].[dbo].[Users] u
                    LEFT JOIN [UserManagementRevamp].[dbo].[Designation] des
                        ON des.Id = u.DesignationId
                    LEFT JOIN [UserManagementRevamp].[dbo].[Department] dept
                        ON dept.Id = u.PrimaryDepartmentId
                    WHERE u.UserName IN @UserNames";

                var userParams = new DynamicParameters();
                userParams.Add("@UserNames", userNames);

                var usersTable = _connectionService.ReturnWithPara2(usersQuery, userParams);

                foreach (var row in usersTable.AsEnumerable())
                {
                    var uName = row.Field<string>("UserName");
                    if (string.IsNullOrWhiteSpace(uName)) continue;

                    var fullName = $"{row.Field<string?>("FirstName")} {row.Field<string?>("LastName")}".Trim();

                    identities[uName] = new UserIdentity
                    {
                        UserName = uName,
                        DisplayName = string.IsNullOrWhiteSpace(fullName) ? uName : fullName,
                        Designation = row.Field<string?>("DesignationName") ?? string.Empty,
                        Division = row.Field<string?>("DepartmentName") ?? string.Empty
                    };
                }
            }

            // Resolve a base UserIdentity (name/designation/division) by username, then
            // stamp the approval-specific fields from the matching step row on top of it.
            UserIdentity Resolve(string userName, WorkflowStepAssignment step)
            {
                var baseIdentity = !string.IsNullOrWhiteSpace(userName) && identities.TryGetValue(userName, out var id)
                    ? id
                    : new UserIdentity { UserName = userName ?? string.Empty, DisplayName = userName ?? string.Empty };

                baseIdentity.ApprovalDate = step?.ApprovalDate;
                baseIdentity.IsApproved = step?.IsApproved;
                baseIdentity.Decision = step?.Decision ?? string.Empty;

                return baseIdentity;
            }

            return (
                Requester: Resolve(rawRequester, null),               // requester has no approval row
                Implementer: Resolve(devDocAssignee, devDocStep),
                DeptHeadApprover: Resolve(deptHeadAssignee, deptHeadStep),
                SecurityOfficer: Resolve(securityAssignee, securityStep),
                Tester: Resolve(testerAssignee, testerStep)
            );
        }




        // Captures full-row (ALL columns) snapshots of every audited table for one CR,
        // keyed by that table's primary key. Used both before and after a workflow
        // operation so WriteRelatedTableAuditChanges can diff and log complete
        // old/new row JSON — never a hand-picked subset of fields.
        // ChangeRequest itself is included in AuditedTables, so this single mechanism
        // now covers the parent CR row as well as its related detail tables.
        private Dictionary<string, Dictionary<int, string>> CaptureRelatedAuditSnapshot(int crId)
        {
            var snapshot = new Dictionary<string, Dictionary<int, string>>(StringComparer.OrdinalIgnoreCase);

            if (crId <= 0)
                return snapshot;

            foreach (var item in AuditedTables)
            {
                // Table and key names come only from the fixed whitelist above.
                string sql = item.Table.Equals("ChangeRequest", StringComparison.OrdinalIgnoreCase)
                    ? $@"
                        SELECT (
                            SELECT *
                            FROM [CRManagementDB].[dbo].[{item.Table}]
                            WHERE {item.Key} = @CRID
                            FOR JSON PATH
                        ) AS JsonData;"
                    : $@"
                        SELECT (
                            SELECT *
                            FROM [CRManagementDB].[dbo].[{item.Table}]
                            WHERE CRID = @CRID
                            FOR JSON PATH
                        ) AS JsonData;";

                var jsonResult = _connectionService.ExecuteScalar(sql, new { CRID = crId });
                var json = jsonResult == null || jsonResult == DBNull.Value
                    ? "[]"
                    : jsonResult.ToString();

                var rows = new Dictionary<int, string>();

                if (!string.IsNullOrWhiteSpace(json))
                {
                    using var document = JsonDocument.Parse(json);

                    foreach (var element in document.RootElement.EnumerateArray())
                    {
                        if (!element.TryGetProperty(item.Key, out var keyElement) ||
                            !keyElement.TryGetInt32(out var recordId))
                            continue;

                        rows[recordId] = JsonSerializer.Serialize(element);
                    }
                }

                snapshot[item.Table] = rows;
            }

            return snapshot;
        }

        private void WriteRelatedTableAuditChanges(
            Dictionary<string, Dictionary<int, string>> before,
            int crId,
            string username,
            string action)
        {
            if (before == null || crId <= 0)
                return;

            var after = CaptureRelatedAuditSnapshot(crId);

            foreach (var table in before.Keys)
            {
                before.TryGetValue(table, out var oldRows);
                after.TryGetValue(table, out var newRows);

                oldRows ??= new Dictionary<int, string>();
                newRows ??= new Dictionary<int, string>();

                var recordIds = oldRows.Keys.Union(newRows.Keys);

                foreach (var recordId in recordIds)
                {
                    oldRows.TryGetValue(recordId, out var oldJson);
                    newRows.TryGetValue(recordId, out var newJson);

                    if (string.Equals(oldJson, newJson, StringComparison.Ordinal))
                        continue;

                    WriteAuditLog(
                        username: username,
                        action: action,
                        tableName: table,
                        recordId: recordId,
                        oldValue: oldJson,
                        newValue: newJson);
                }
            }
        }

        private void WriteAuditLog(string username, string action, string tableName, int recordId, string oldValue, string newValue)
        {
            const string sql = @"
                INSERT INTO [CRManagementDB].[dbo].[AuditLog]
                    (Username, Action, TableName, RecordID, OldValue, NewValue, ActionDate, Active)
                VALUES
                    (@Username, @Action, @TableName, @RecordID, @OldValue, @NewValue, @ActionDate, @Active)";

            var parameters = new DynamicParameters();
            parameters.Add("@Username", username ?? string.Empty);
            parameters.Add("@Action", action);
            parameters.Add("@TableName", tableName);
            parameters.Add("@RecordID", recordId);
            parameters.Add("@OldValue", oldValue);
            parameters.Add("@NewValue", newValue);
            parameters.Add("@ActionDate", DateTime.Now);
            parameters.Add("@Active", true);

            _connectionService.ExecuteWithPara(sql, parameters);
        }

    }
}