using Microsoft.EntityFrameworkCore;
using VertexERP.Models;

namespace VertexERP.Data
{
    public class ApplicationDbContext : DbContext
    {
        private readonly IHttpContextAccessor? _httpContextAccessor;
        public ApplicationDbContext(DbContextOptions<ApplicationDbContext> options, IHttpContextAccessor? httpContextAccessor = null)
            : base(options)
        {
            _httpContextAccessor = httpContextAccessor;
        }

        public DbSet<BiometricEmployeeExclusion> BiometricEmployeeExclusions => Set<BiometricEmployeeExclusion>();
        public DbSet<BiometricEnrollment> BiometricEnrollments => Set<BiometricEnrollment>();
        public DbSet<ModuleState> ModuleStates => Set<ModuleState>();
        public DbSet<AuditLog> AuditLogs => Set<AuditLog>();
        public DbSet<NotificationReadReceipt> NotificationReadReceipts => Set<NotificationReadReceipt>();
        public DbSet<EmployeeFeedback> EmployeeFeedbacks => Set<EmployeeFeedback>();
        public DbSet<FeedbackDocument> FeedbackDocuments => Set<FeedbackDocument>();
        public DbSet<FeedbackDocumentSubmission> FeedbackDocumentSubmissions => Set<FeedbackDocumentSubmission>();
        public DbSet<FeedbackDocumentAsset> FeedbackDocumentAssets => Set<FeedbackDocumentAsset>();

        public DbSet<WhatsAppDeliveryEvent> WhatsAppDeliveryEvents => Set<WhatsAppDeliveryEvent>();
        public DbSet<WhatsAppTaskNotification> WhatsAppTaskNotifications => Set<WhatsAppTaskNotification>();
        public DbSet<WhatsAppLeaveEvent> WhatsAppLeaveEvents => Set<WhatsAppLeaveEvent>();

        // Task and outbox row are committed by the same EF transaction, in every assignment path.
        private void QueueNewTaskNotifications()
        {
            ChangeTracker.DetectChanges();
            var tasks = ChangeTracker.Entries<WorkTask>().Where(e => e.State == EntityState.Added).Select(e => e.Entity).ToList();
            foreach (var task in tasks)
                if (!ChangeTracker.Entries<WhatsAppTaskNotification>().Any(e => e.State != EntityState.Detached && ReferenceEquals(e.Entity.Task, task)))
                    WhatsAppTaskNotifications.Add(new WhatsAppTaskNotification { Task = task, AssigneeId = task.AssigneeId });
        }

        private List<AuditLog> CaptureAuditLogs()
        {
            ChangeTracker.DetectChanges();
            var logs = ChangeTracker.Entries().ToList()
                .Select(entry => VertexERP.Services.AuditLogFactory.Create(entry, _httpContextAccessor?.HttpContext?.User))
                .OfType<AuditLog>().ToList();
            AuditLogs.AddRange(logs);
            return logs;
        }

        public override int SaveChanges(bool acceptAllChangesOnSuccess)
        {
            SynchronizeMasterLabelsAsync(false).GetAwaiter().GetResult();
            QueueNewTaskNotifications();
            var logs = CaptureAuditLogs();
            try { return base.SaveChanges(acceptAllChangesOnSuccess); }
            catch { foreach (var log in logs) Entry(log).State = EntityState.Detached; throw; }
        }

        public override async Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
        {
            await SynchronizeMasterLabelsAsync(true, cancellationToken);
            QueueNewTaskNotifications();
            var logs = CaptureAuditLogs();
            try { return await base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken); }
            catch { foreach (var log in logs) Entry(log).State = EntityState.Detached; throw; }
        }

        private async Task SynchronizeMasterLabelsAsync(bool asyncQueries, CancellationToken cancellationToken = default)
        {
            ChangeTracker.DetectChanges();
            var renamedDepartments = ChangeTracker.Entries<Department>()
                .Where(entry => entry.State == EntityState.Modified && entry.Property(x => x.DepartmentName).IsModified)
                .Select(entry => new { Department = entry.Entity, PreviousName = entry.Property(x => x.DepartmentName).OriginalValue }).ToList();
            foreach (var renamed in renamedDepartments)
            {
                var department = renamed.Department;
                var previousName = renamed.PreviousName;
                var query = Employees.Where(employee => employee.DepartmentId == department.Id
                    || (employee.DepartmentId == null && employee.Department == previousName));
                var employees = asyncQueries ? await query.ToListAsync(cancellationToken) : query.ToList();
                foreach (var employee in employees.Where(employee => employee.DepartmentId == department.Id
                    || (employee.DepartmentId == null && employee.Department == previousName)))
                {
                    employee.DepartmentId = department.Id;
                    employee.Department = department.DepartmentName;
                }
            }
            ChangeTracker.DetectChanges();
            var assignedEmployees = ChangeTracker.Entries<Employee>()
                .Where(entry => (entry.State == EntityState.Added || entry.State == EntityState.Modified)
                    && entry.Entity.DepartmentId.HasValue
                    && (entry.State == EntityState.Added || entry.Property(x => x.DepartmentId).IsModified || entry.Property(x => x.Department).IsModified))
                .Select(entry => entry.Entity).ToList();
            var departmentIds = assignedEmployees.Select(employee => employee.DepartmentId!.Value).Distinct().ToList();
            if (departmentIds.Count > 0)
            {
                var departmentQuery = Departments.Where(department => departmentIds.Contains(department.Id));
                var masters = asyncQueries ? await departmentQuery.ToListAsync(cancellationToken) : departmentQuery.ToList();
                foreach (var employee in assignedEmployees)
                {
                    var master = masters.FirstOrDefault(department => department.Id == employee.DepartmentId);
                    if (master != null) employee.Department = master.DepartmentName;
                }
            }
            var renamedEmployees = ChangeTracker.Entries<Employee>()
                .Where(entry => entry.State == EntityState.Modified && entry.Property(x => x.FullName).IsModified)
                .Select(entry => entry.Entity).ToList();
            foreach (var employee in renamedEmployees)
            {
                var query = AppUsers.Where(user => user.EmployeeId == employee.Id);
                var users = asyncQueries ? await query.ToListAsync(cancellationToken) : query.ToList();
                foreach (var user in users.Where(user => user.EmployeeId == employee.Id))
                    user.FullName = employee.FullName;
            }
        }

        public DbSet<AppUser> AppUsers => Set<AppUser>();
        public DbSet<PasswordResetToken> PasswordResetTokens => Set<PasswordResetToken>();
        public DbSet<EmployeeCompany> EmployeeCompanies => Set<EmployeeCompany>();
        public DbSet<Employee> Employees => Set<Employee>();
        public DbSet<Department> Departments => Set<Department>();
        public DbSet<BiometricDevice> BiometricDevices => Set<BiometricDevice>();
        public DbSet<AttendanceLog> AttendanceLogs => Set<AttendanceLog>();
        public DbSet<EmployeeDeviceMapping> EmployeeDeviceMappings => Set<EmployeeDeviceMapping>();
        public DbSet<WorkTask> WorkTasks => Set<WorkTask>();
        public DbSet<ErpProject> Projects => Set<ErpProject>();
        public DbSet<ProjectEmployee> ProjectEmployees => Set<ProjectEmployee>();
        public DbSet<ProjectTeam> ProjectTeams => Set<ProjectTeam>();
        public DbSet<ProjectTeamMember> ProjectTeamMembers => Set<ProjectTeamMember>();
        public DbSet<ProjectTimeEntry> ProjectTimeEntries => Set<ProjectTimeEntry>();
        public DbSet<ProjectCost> ProjectCosts => Set<ProjectCost>();
        public DbSet<ProjectEnquiry> ProjectEnquiries => Set<ProjectEnquiry>();
        public DbSet<LeaveRequest> LeaveRequests => Set<LeaveRequest>();
        public DbSet<EmployeeLeaveBalance> EmployeeLeaveBalances => Set<EmployeeLeaveBalance>();
        public DbSet<ManualLeaveBalance> ManualLeaveBalances => Set<ManualLeaveBalance>();
        public DbSet<LeaveCalculation> LeaveCalculations => Set<LeaveCalculation>();
        public DbSet<QueryTicket> QueryTickets => Set<QueryTicket>();
        public DbSet<EmployeeBankDetail> EmployeeBankDetails => Set<EmployeeBankDetail>();
        public DbSet<BankDetailUpdateRequest> BankDetailUpdateRequests => Set<BankDetailUpdateRequest>();
        public DbSet<EmployeeSalaryDetail> EmployeeSalaryDetails => Set<EmployeeSalaryDetail>();
        public DbSet<EmployeeDocument> EmployeeDocuments => Set<EmployeeDocument>();
        public DbSet<EmployeeAsset> EmployeeAssets => Set<EmployeeAsset>();
        public DbSet<AttendanceRequest> AttendanceRequests => Set<AttendanceRequest>();
        public DbSet<ExpenseClaim> ExpenseClaims => Set<ExpenseClaim>();
        public DbSet<ExpenseAdvance> ExpenseAdvances => Set<ExpenseAdvance>();
        public DbSet<RecruitmentHiringRecord> RecruitmentHiringRecords => Set<RecruitmentHiringRecord>();
        public DbSet<GeneratedSalarySlip> GeneratedSalarySlips => Set<GeneratedSalarySlip>();
        public DbSet<EmployeeNotificationDismissal> EmployeeNotificationDismissals => Set<EmployeeNotificationDismissal>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            modelBuilder.Entity<WhatsAppLeaveEvent>().HasIndex(x => x.EventKey).IsUnique();
            modelBuilder.Entity<WhatsAppDeliveryEvent>(entity => {
                entity.HasIndex(x => x.EventKey).IsUnique();
                entity.HasIndex(x => new { x.Applied, x.RequestId });
            });
            modelBuilder.Entity<WhatsAppTaskNotification>(entity => {
                entity.HasIndex(x => x.TaskId).IsUnique();
                entity.HasIndex(x => new { x.Status, x.NextAttemptAtUtc });
                entity.HasOne(x => x.Task).WithMany().HasForeignKey(x => x.TaskId).OnDelete(DeleteBehavior.Cascade);
            });
            modelBuilder.Entity<BiometricEnrollment>().HasOne(x => x.Employee).WithMany()
                .HasForeignKey(x => x.EmployeeId).OnDelete(DeleteBehavior.SetNull);
            modelBuilder.Entity<EmployeeCompany>().HasData(
                new EmployeeCompany { Code = "VAS", Name = "Vertex Automation System Pvt. Ltd.", LastIssuedNumber = 179 },
                new EmployeeCompany { Code = "VPC", Name = "Vertex Power Controls Pvt. Ltd.", LastIssuedNumber = 177 });
            modelBuilder.Entity<Employee>().HasOne<EmployeeCompany>().WithMany()
                .HasForeignKey(x => x.CompanyCode).OnDelete(DeleteBehavior.Restrict);
            modelBuilder.Entity<ProjectTeam>(entity =>
            {
                entity.Property<string>("NormalizedName").HasComputedColumnSql("lower(btrim(\"Name\"))", stored: true);
                entity.HasIndex("NormalizedName").IsUnique();
            });
            modelBuilder.Entity<ProjectTeamMember>(entity =>
            {
                entity.HasKey(x => new { x.TeamId, x.EmployeeId });
                entity.HasOne(x => x.Team).WithMany().HasForeignKey(x => x.TeamId).OnDelete(DeleteBehavior.Cascade);
                entity.HasOne(x => x.Employee).WithMany().HasForeignKey(x => x.EmployeeId).OnDelete(DeleteBehavior.Cascade);
            });
            modelBuilder.Entity<ErpProject>().HasOne(x => x.Team).WithMany().HasForeignKey(x => x.TeamId).OnDelete(DeleteBehavior.Restrict);
            modelBuilder.Entity<ErpProject>().Property(x => x.Budget).HasPrecision(18, 2);
            modelBuilder.Entity<WorkTask>().HasOne(x => x.Project).WithMany().HasForeignKey(x => x.ProjectId).OnDelete(DeleteBehavior.Restrict);
            modelBuilder.Entity<ProjectTimeEntry>(entity =>
            {
                entity.Property(x => x.Hours).HasPrecision(5, 2);
                entity.HasOne(x => x.Project).WithMany().HasForeignKey(x => x.ProjectId).OnDelete(DeleteBehavior.Restrict);
                entity.HasOne(x => x.Employee).WithMany().HasForeignKey(x => x.EmployeeId).OnDelete(DeleteBehavior.Restrict);
                entity.HasIndex(x => new { x.EmployeeId, x.WorkDate });
            });
            modelBuilder.Entity<ProjectCost>(entity =>
            {
                entity.Property(x => x.Amount).HasPrecision(18, 2);
                entity.HasOne(x => x.Project).WithMany().HasForeignKey(x => x.ProjectId).OnDelete(DeleteBehavior.Restrict);
            });
            modelBuilder.Entity<ProjectEnquiry>().HasOne(x => x.Project).WithMany().HasForeignKey(x => x.ProjectId).OnDelete(DeleteBehavior.Restrict);
            modelBuilder.Entity<ManualLeaveBalance>(entity =>
            {
                entity.HasIndex(x => new { x.EmployeeId, x.Year, x.Category }).IsUnique();
                entity.Property(x => x.TotalDays).HasPrecision(10, 2);
                entity.Property(x => x.UsedDays).HasPrecision(10, 2);
                entity.HasOne(x => x.Employee).WithMany().HasForeignKey(x => x.EmployeeId).OnDelete(DeleteBehavior.Cascade);
            });
modelBuilder.Entity<EmployeeLeaveBalance>(entity =>
            {
                entity.HasKey(x => new { x.EmployeeId, x.Year });
                entity.Property(x => x.TotalDays).HasPrecision(10, 2);
                entity.Property(x => x.UsedAdjustment).HasPrecision(10, 2);
                entity.HasOne(x => x.Employee).WithMany().HasForeignKey(x => x.EmployeeId).OnDelete(DeleteBehavior.Cascade);
            });
            modelBuilder.Entity<ProjectEmployee>(entity =>
            {
                entity.HasKey(item => new { item.ProjectId, item.EmployeeId });
                entity.HasOne(item => item.Project).WithMany().HasForeignKey(item => item.ProjectId).OnDelete(DeleteBehavior.Cascade);
                entity.HasOne(item => item.Employee).WithMany().HasForeignKey(item => item.EmployeeId).OnDelete(DeleteBehavior.Cascade);
            });
            modelBuilder.Entity<AuditLog>().HasIndex(log => new { log.OccurredAtUtc, log.Id });
            modelBuilder.Entity<ErpProject>(entity =>
            {
                entity.HasIndex(item => item.ProjectCode).IsUnique();
                entity.HasOne(item => item.Department).WithMany().HasForeignKey(item => item.DepartmentId).OnDelete(DeleteBehavior.Restrict);
                entity.HasOne(item => item.Manager).WithMany().HasForeignKey(item => item.ManagerId).OnDelete(DeleteBehavior.Restrict);
            });
            modelBuilder.HasSequence<long>("EmployeeCodeSequence");
            modelBuilder.Entity<AttendanceRequest>(entity =>
            {
                entity.HasIndex(request => new { request.EmployeeId, request.AttendanceDate })
                    .IsUnique().HasFilter("\"Status\" = 'Pending'");
                entity.HasOne(request => request.Employee).WithMany()
                    .HasForeignKey(request => request.EmployeeId).OnDelete(DeleteBehavior.Restrict);
            });
            modelBuilder.Entity<LeaveCalculation>(entity =>
            {
                entity.HasIndex(x => new { x.EmployeeId, x.Year }).IsUnique();
                entity.Property(x => x.OpeningEL).HasPrecision(10, 2);
                entity.Property(x => x.OpeningEW).HasPrecision(10, 2);
                entity.Property(x => x.OpeningCL).HasPrecision(10, 2);
                entity.Property(x => x.OpeningML).HasPrecision(10, 2);
                entity.HasOne(x => x.Employee).WithMany().HasForeignKey(x => x.EmployeeId).OnDelete(DeleteBehavior.Cascade);
            });
            modelBuilder.Entity<EmployeeAsset>(entity =>
            {
                entity.HasIndex(asset => asset.AssetTag).IsUnique().HasFilter("\"Status\" <> 'Declined'");
                entity.HasOne(asset => asset.Employee).WithMany()
                    .HasForeignKey(asset => asset.EmployeeId).OnDelete(DeleteBehavior.Restrict);
            });

            modelBuilder.Entity<AppUser>(entity =>
            {
                entity.ToTable("Users");
                entity.HasIndex(user => user.NormalizedUsername).IsUnique();
                entity.HasIndex(user => user.EmployeeId).IsUnique();
                entity.Property(user => user.CreatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
                entity.HasOne(user => user.Employee)
                    .WithOne()
                    .HasForeignKey<AppUser>(user => user.EmployeeId)
                    .OnDelete(DeleteBehavior.SetNull);
            });

            modelBuilder.Entity<Employee>(entity =>
            {
                entity.ToTable("Employees", table => table.HasCheckConstraint("CK_Employees_EmployeeCategory", "\"EmployeeCategory\" IS NULL OR \"EmployeeCategory\" IN ('Blue Collar', 'White Collar')"));
                entity.HasIndex(employee => employee.EmployeeCode).IsUnique();
                entity.HasIndex(employee => employee.Email).IsUnique();
                entity.HasIndex(employee => employee.PhoneNumber).IsUnique();
                entity.Property(employee => employee.CreatedDate).HasDefaultValueSql("CURRENT_TIMESTAMP");
                entity.HasOne(employee => employee.ReportingManager)
                    .WithMany(manager => manager.DirectReports)
                    .HasForeignKey(employee => employee.ReportingManagerId)
                    .OnDelete(DeleteBehavior.Restrict);
            });
            modelBuilder.Entity<PasswordResetToken>(entity =>
            {
                entity.ToTable("PasswordResetTokens");
                entity.HasIndex(token => new { token.AppUserId, token.ExpiresAtUtc });
                entity.HasOne(token => token.AppUser).WithMany().HasForeignKey(token => token.AppUserId).OnDelete(DeleteBehavior.Cascade);
            });
            modelBuilder.Entity<ExpenseAdvance>(entity =>
            {
                entity.Property(x => x.Amount).HasPrecision(18, 2);
                entity.Property(x => x.ReceivedAmount).HasPrecision(18, 2);
                entity.HasIndex(x => new { x.EmployeeId, x.PaidAtUtc });
                entity.HasOne(x => x.Employee).WithMany().HasForeignKey(x => x.EmployeeId).OnDelete(DeleteBehavior.Restrict);
            });
            modelBuilder.Entity<ExpenseClaim>(entity =>
            {
                entity.ToTable("ExpenseClaims");
                entity.HasIndex(claim => new { claim.EmployeeId, claim.SubmittedAtUtc });
                entity.HasIndex(claim => new { claim.ReportingManagerId, claim.Status });
                entity.HasIndex(claim => new { claim.WorkflowStage, claim.ForwardedToEmployeeId });
                entity.HasOne(claim => claim.ForwardedToEmployee).WithMany().HasForeignKey(claim => claim.ForwardedToEmployeeId).OnDelete(DeleteBehavior.Restrict);
                entity.HasOne<AppUser>().WithMany().HasForeignKey(claim => claim.ManagerDecidedByUserId).OnDelete(DeleteBehavior.SetNull);
                entity.HasOne<AppUser>().WithMany().HasForeignKey(claim => claim.ForwardedByUserId).OnDelete(DeleteBehavior.SetNull);
                entity.HasOne<AppUser>().WithMany().HasForeignKey(claim => claim.RecipientRespondedByUserId).OnDelete(DeleteBehavior.SetNull);

                entity.Property(claim => claim.Amount).HasPrecision(18, 2);
                entity.Property(claim => claim.RequiresHrApproval).HasDefaultValue(false);
                entity.Property(claim => claim.SubmittedAtUtc).HasDefaultValueSql("CURRENT_TIMESTAMP");
                entity.HasOne(claim => claim.Employee).WithMany().HasForeignKey(claim => claim.EmployeeId).OnDelete(DeleteBehavior.Restrict);
                entity.HasOne(claim => claim.ReportingManager).WithMany().HasForeignKey(claim => claim.ReportingManagerId).OnDelete(DeleteBehavior.Restrict);
                entity.HasOne(claim => claim.DecidedByUser).WithMany().HasForeignKey(claim => claim.DecidedByUserId).OnDelete(DeleteBehavior.SetNull);
            });
            modelBuilder.Entity<RecruitmentHiringRecord>(entity =>
            {
                entity.ToTable("RecruitmentHiringRecords");
                entity.HasIndex(record => new { record.DepartmentId, record.Year, record.Month, record.WeekNumber }).IsUnique();
                entity.Property(record => record.CreatedAtUtc).HasDefaultValueSql("CURRENT_TIMESTAMP");
                entity.Property(record => record.UpdatedAtUtc).HasDefaultValueSql("CURRENT_TIMESTAMP");
                entity.HasOne(record => record.Department).WithMany().HasForeignKey(record => record.DepartmentId).OnDelete(DeleteBehavior.Restrict);
            });

            modelBuilder.Entity<LeaveRequest>(entity =>
            {
                entity.ToTable("LeaveRequests");
                entity.HasOne(request => request.SubmittedByHrUser).WithMany()
                    .HasForeignKey(request => request.SubmittedByHrUserId).OnDelete(DeleteBehavior.Restrict);
                entity.Property(request => request.AppliedAtUtc).HasDefaultValueSql("CURRENT_TIMESTAMP");
                entity.HasOne(request => request.Employee).WithMany()
                    .HasForeignKey(request => request.EmployeeId)
                    .OnDelete(DeleteBehavior.Restrict);
                entity.HasOne(request => request.AssignedApproverEmployee).WithMany()
                    .HasForeignKey(request => request.AssignedApproverEmployeeId).OnDelete(DeleteBehavior.Restrict);
                entity.HasOne(request => request.DecidedByUser).WithMany()
                    .HasForeignKey(request => request.DecidedByUserId).OnDelete(DeleteBehavior.SetNull);
            });

            modelBuilder.Entity<QueryTicket>(entity =>
            {
                entity.ToTable("QueryTickets");
                entity.HasIndex(ticket => new { ticket.EmployeeId, ticket.CreatedAtUtc });
                entity.HasIndex(ticket => new { ticket.ReportingManagerId, ticket.Status });
                entity.Property(ticket => ticket.CreatedAtUtc).HasDefaultValueSql("CURRENT_TIMESTAMP");
                entity.HasOne(ticket => ticket.Employee).WithMany().HasForeignKey(ticket => ticket.EmployeeId).OnDelete(DeleteBehavior.Restrict);
                entity.HasOne(ticket => ticket.ReportingManager).WithMany().HasForeignKey(ticket => ticket.ReportingManagerId).OnDelete(DeleteBehavior.Restrict);
                entity.HasOne(ticket => ticket.ResolvedByUser).WithMany().HasForeignKey(ticket => ticket.ResolvedByUserId).OnDelete(DeleteBehavior.SetNull);
            });
            modelBuilder.Entity<NotificationReadReceipt>(entity => {
                entity.ToTable("NotificationReadReceipts");
                entity.HasIndex(x => new { x.UserId, x.EventKey }).IsUnique();
                entity.HasOne(x => x.User).WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
            });
            modelBuilder.Entity<FeedbackDocument>(entity => {
                entity.ToTable("FeedbackDocuments"); entity.HasIndex(x => x.PublishedAtUtc);
                entity.HasOne<AppUser>().WithMany().HasForeignKey(x => x.PublishedByUserId).OnDelete(DeleteBehavior.Restrict);
            });
            modelBuilder.Entity<FeedbackDocumentSubmission>(entity => {
                entity.ToTable("FeedbackDocumentSubmissions"); entity.HasIndex(x => new { x.DocumentId, x.EmployeeId }).IsUnique();
                entity.HasOne(x => x.Document).WithMany(x => x.Submissions).HasForeignKey(x => x.DocumentId).OnDelete(DeleteBehavior.Restrict);
                entity.HasOne(x => x.Employee).WithMany().HasForeignKey(x => x.EmployeeId).OnDelete(DeleteBehavior.Restrict);
                entity.HasOne<AppUser>().WithMany().HasForeignKey(x => x.SubmittedByUserId).OnDelete(DeleteBehavior.Restrict);
            });
            modelBuilder.Entity<FeedbackDocumentAsset>(entity => {
                entity.ToTable("FeedbackDocumentAssets"); entity.HasIndex(x => x.StoredFileName).IsUnique();
                entity.HasOne(x => x.Document).WithMany(x => x.Assets).HasForeignKey(x => x.DocumentId).OnDelete(DeleteBehavior.Restrict);
                entity.HasOne(x => x.Submission).WithMany(x => x.Assets).HasForeignKey(x => x.SubmissionId).OnDelete(DeleteBehavior.Restrict);
            });
            modelBuilder.Entity<EmployeeFeedback>(entity =>
            {
                entity.ToTable("EmployeeFeedbacks");
                entity.HasIndex(x => x.SubmittedAtUtc);
                entity.HasOne(x => x.SubmittedByUser).WithMany().HasForeignKey(x => x.SubmittedByUserId).OnDelete(DeleteBehavior.SetNull);
            });
            modelBuilder.Entity<EmployeeBankDetail>(entity => { entity.ToTable("EmployeeBankDetails"); entity.HasIndex(x => x.EmployeeId).IsUnique(); entity.HasOne(x => x.Employee).WithOne().HasForeignKey<EmployeeBankDetail>(x => x.EmployeeId).OnDelete(DeleteBehavior.Cascade); });
            modelBuilder.Entity<BankDetailUpdateRequest>(entity => { entity.ToTable("BankDetailUpdateRequests"); entity.HasIndex(x => new { x.EmployeeId, x.Status }); entity.HasOne(x => x.Employee).WithMany().HasForeignKey(x => x.EmployeeId).OnDelete(DeleteBehavior.Cascade); });
            modelBuilder.Entity<EmployeeSalaryDetail>(entity => { entity.ToTable("EmployeeSalaryDetails"); entity.HasIndex(x => x.EmployeeId).IsUnique(); entity.Property(x => x.BasicSalary).HasPrecision(18,2); entity.Property(x => x.HouseRentAllowance).HasPrecision(18,2); entity.Property(x => x.ConveyanceAllowance).HasPrecision(18,2); entity.Property(x => x.SpecialAllowance).HasPrecision(18,2); entity.Property(x => x.ProvidentFund).HasPrecision(18,2); entity.Property(x => x.ProfessionalTax).HasPrecision(18,2); entity.Property(x => x.Tds).HasPrecision(18,2); entity.Property(x => x.OtherDeductions).HasPrecision(18,2); entity.HasOne(x => x.Employee).WithOne().HasForeignKey<EmployeeSalaryDetail>(x => x.EmployeeId).OnDelete(DeleteBehavior.Cascade); });
            modelBuilder.Entity<GeneratedSalarySlip>(entity => { entity.ToTable("GeneratedSalarySlips"); entity.Property(x => x.SalaryDays).HasPrecision(5,2); entity.HasIndex(x => new { x.EmployeeId, x.Year, x.Month }).IsUnique(); entity.Property(x => x.BasicSalary).HasPrecision(18,2); entity.Property(x => x.HouseRentAllowance).HasPrecision(18,2); entity.Property(x => x.ConveyanceAllowance).HasPrecision(18,2); entity.Property(x => x.SpecialAllowance).HasPrecision(18,2); entity.Property(x => x.ProvidentFund).HasPrecision(18,2); entity.Property(x => x.ProfessionalTax).HasPrecision(18,2); entity.Property(x => x.Tds).HasPrecision(18,2); entity.Property(x => x.OtherDeductions).HasPrecision(18,2); entity.Property(x => x.LeaveDeduction).HasPrecision(18,2); entity.Property(x => x.ApprovedLeaveDays).HasPrecision(8,2); entity.HasOne(x => x.Employee).WithMany().HasForeignKey(x => x.EmployeeId).OnDelete(DeleteBehavior.Cascade); entity.HasOne(x => x.GeneratedByUser).WithMany().HasForeignKey(x => x.GeneratedByUserId).OnDelete(DeleteBehavior.Restrict); });
            modelBuilder.Entity<EmployeeNotificationDismissal>(entity => { entity.ToTable("EmployeeNotificationDismissals"); entity.HasIndex(x => new { x.EmployeeId, x.SourceType, x.SourceId }).IsUnique(); entity.HasOne(x => x.Employee).WithMany().HasForeignKey(x => x.EmployeeId).OnDelete(DeleteBehavior.Cascade); });
            modelBuilder.Entity<EmployeeDocument>(entity =>
            {
                entity.ToTable("EmployeeDocuments");
                entity.HasIndex(x => new { x.EmployeeId, x.DocumentType });
                entity.Property(x => x.UploadedAtUtc).HasDefaultValueSql("CURRENT_TIMESTAMP");
                entity.HasOne(x => x.Employee).WithMany().HasForeignKey(x => x.EmployeeId).OnDelete(DeleteBehavior.Cascade);
            });

            modelBuilder.Entity<Department>(entity =>
            {
                entity.ToTable("Departments");
                entity.HasIndex(department => department.DepartmentName).IsUnique();
                entity.HasIndex(department => department.DepartmentCode).IsUnique();
                entity.Property(department => department.CreatedDate).HasDefaultValueSql("CURRENT_TIMESTAMP");
                entity.HasMany(department => department.Employees)
                    .WithOne(employee => employee.DepartmentEntity)
                    .HasForeignKey(employee => employee.DepartmentId)
                    .OnDelete(DeleteBehavior.Restrict);
                entity.HasOne(department => department.Manager)
                    .WithMany()
                    .HasForeignKey(department => department.ManagerId)
                    .OnDelete(DeleteBehavior.SetNull);
            });

            modelBuilder.Entity<BiometricDevice>(entity =>
            {
                entity.ToTable("BiometricDevices");
                entity.HasIndex(device => device.SerialNumber).IsUnique();
                entity.Property(device => device.CreatedAtUtc).HasDefaultValueSql("CURRENT_TIMESTAMP");
            });

            modelBuilder.Entity<EmployeeDeviceMapping>(entity =>
            {
                entity.ToTable("EmployeeDeviceMapping");
                entity.HasIndex(mapping => new { mapping.BiometricDeviceId, mapping.DeviceUserId }).IsUnique();
                entity.HasIndex(mapping => new { mapping.BiometricDeviceId, mapping.EmployeeId }).IsUnique();
                entity.HasOne(mapping => mapping.BiometricDevice)
                    .WithMany(device => device.EmployeeMappings)
                    .HasForeignKey(mapping => mapping.BiometricDeviceId)
                    .OnDelete(DeleteBehavior.Cascade);
                entity.HasOne(mapping => mapping.Employee)
                    .WithMany()
                    .HasForeignKey(mapping => mapping.EmployeeId)
                    .OnDelete(DeleteBehavior.Restrict);
            });

            modelBuilder.Entity<AttendanceLog>(entity =>
            {
                entity.ToTable("AttendanceLogs");
                entity.HasIndex(log => log.UniqueHash).IsUnique();
                entity.HasIndex(log => new { log.BiometricDeviceId, log.DeviceUserId, log.PunchTime }).IsUnique();
                entity.HasIndex(log => new { log.EmployeeId, log.PunchTime });
                entity.Property(log => log.PunchTime).HasColumnType("timestamp without time zone");
                entity.Property(log => log.Latitude).HasPrecision(9, 6);
                entity.Property(log => log.Longitude).HasPrecision(9, 6);
                entity.Property(log => log.AccuracyMetres).HasPrecision(10, 2);
                entity.Property(log => log.ReceivedAtUtc).HasDefaultValueSql("CURRENT_TIMESTAMP");
                entity.HasOne(log => log.BiometricDevice)
                    .WithMany(device => device.AttendanceLogs)
                    .HasForeignKey(log => log.BiometricDeviceId)
                    .OnDelete(DeleteBehavior.Restrict);
                entity.HasOne(log => log.Employee)
                    .WithMany()
                    .HasForeignKey(log => log.EmployeeId)
                    .OnDelete(DeleteBehavior.SetNull);
            });

            modelBuilder.Entity<WorkTask>(entity =>
            {
                entity.ToTable("Tasks");
                entity.HasIndex(task => task.ManagerId);
                entity.HasIndex(task => task.AssigneeId);
                entity.HasIndex(task => new { task.Status, task.DueDate });
                entity.Property(task => task.CreatedAtUtc).HasDefaultValueSql("CURRENT_TIMESTAMP");
                entity.Property(task => task.DueDate).HasColumnType("date");
                entity.HasOne(task => task.Manager).WithMany()
                    .HasForeignKey(task => task.ManagerId).OnDelete(DeleteBehavior.Restrict);
                entity.HasOne(task => task.Assignee).WithMany()
                    .HasForeignKey(task => task.AssigneeId).OnDelete(DeleteBehavior.Restrict);
            });
        }
    }
}
