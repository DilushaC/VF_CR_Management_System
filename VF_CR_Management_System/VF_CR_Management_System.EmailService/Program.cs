
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using VF_CR_Management_System.Business.Authentication;
using VF_CR_Management_System.Business.ChangeRequestHandler;
using VF_CR_Management_System.Business.ConnectionHandler;
using VF_CR_Management_System.Business.DivisionHandler;
using VF_CR_Management_System.Business.EmailHandler;
using VF_CR_Management_System.Business.MastersHandler;
using VF_CR_Management_System.Business.ModuleHandler;
using VF_CR_Management_System.Business.UserHandler;
using VF_CR_Management_System.Business.VendorHandler;
using VF_CR_Management_System.Data.Context;
using System;
using System.IO;
using System.Threading.Tasks;

namespace VF_CR_Management_System.EmailService
{
    public class Program
    {
        public static async Task Main(string[] args)
        {
            Console.WriteLine(
                "Welcome to CR Management System Mail Service!");

            try
            {
                // ---------------------------------------
                // 1. CONFIGURATION
                // ---------------------------------------

                string baseDirectory = AppContext.BaseDirectory;

                Console.WriteLine("Application Base Directory:");
                Console.WriteLine(baseDirectory);

                string configPath = Path.Combine(
                    baseDirectory,
                    "appsettings.json");

                Console.WriteLine("Looking for configuration:");
                Console.WriteLine(configPath);

                if (!File.Exists(configPath))
                {
                    throw new FileNotFoundException(
                        "appsettings.json does not exist.",
                        configPath);
                }

                Console.WriteLine("appsettings.json FOUND!");

                IConfiguration config = new ConfigurationBuilder()
                    .SetBasePath(baseDirectory)
                    .AddJsonFile(
                        "appsettings.json",
                        optional: false,
                        reloadOnChange: true)
                    .Build();

                // ---------------------------------------
                // 2. DEPENDENCY INJECTION
                // ---------------------------------------

                var services = new ServiceCollection();

                services.AddSingleton<IHttpContextAccessor,
                    HttpContextAccessor>();

                services.AddSingleton<IConfiguration>(config);

                services.AddScoped<DapperContext>();
                services.AddScoped<_ConnectionService>();
                services.AddScoped<ADAuthentication>();

                services.AddScoped<IUserService, UserService>();
                services.AddScoped<IChangeRequestService, ChangeRequestService>();
                services.AddScoped<IModuleService, ModuleService>();
                services.AddScoped<IDivisionService, DivisionService>();
                services.AddScoped<IVendorService, VendorService>();
                services.AddScoped<IMastersService, MastersService>();

                services.AddScoped<
                    VF_CR_Management_System.Business.EmailHandler.IEmailService,
                    VF_CR_Management_System.Business.EmailHandler.EmailService>();

                services.AddScoped<
                    IEmailTemplateRenderer,
                    EmailTemplateRenderer>();

                services.AddScoped<CREmailService>();

                using var serviceProvider =
                    services.BuildServiceProvider();

                Console.WriteLine("Service Provider created.");

                // ---------------------------------------
                // 3. RESOLVE EMAIL SERVICE
                // ---------------------------------------

                using var scope = serviceProvider.CreateScope();

                var emailService = scope.ServiceProvider
                    .GetRequiredService<CREmailService>();

                Console.WriteLine("CREmailService resolved.");

                // ---------------------------------------
                // 4. EXECUTE EMAIL PROCESSES
                // ---------------------------------------

                // 1. Pending approval notifications.
                // Includes StepOrder 3 tester assignment.
                await RunJobAsync(
                    "Reminder Notification",
                    emailService.SendReminder1);

                // 2. QA Testing Passed notification.
                // Condition: StepOrder = 3 AND IsApproved = 1.
                // Recipient: Approval.AssignedBy.
                // Template: TestingPassed.cshtml.
                await RunJobAsync(
                    "QA Testing Passed Notification",
                    emailService.SendTestingPassedNotification);

                // 3. QA Testing Failed notification.
                // Condition: StepOrder = 3 AND IsApproved = 0.
                // Recipient: Developer assigned at StepOrder 2.
                // Template: TestingFailed.cshtml.
                await RunJobAsync(
                    "QA Testing Failed Notification",
                    emailService.SendTestingFailedNotification);

                // 4. Division Head rejection notification.
                await RunJobAsync(
                    "Division Head Rejection Notification",
                    emailService.SendRejectionNotification1);

                // 5. IS Security rejection notification.
                await RunJobAsync(
                    "IS Officer Rejection Notification",
                    emailService.SendISSecurityRejectionNotification);

                // 6. HOD Final Approval Required notification.
                //
                // Trigger:
                // StepOrder = 8 AND IsApproved = 1.
                //
                // Recipient:
                // Approval.AssignedTo at StepOrder = 9.
                //
                // Template:
                // HODFinalApprovalRequired.cshtml.
                await RunJobAsync(
                    "HOD Final Approval Notification",
                    emailService.SendFinalApprovalNotification);

                await RunJobAsync(
                    "Approval For Live Deployment Notification",
                    emailService.SendApprovalForLiveNotification);

                await RunJobAsync(
                    "Successfully Deployed Notification",
                    emailService.SendSuccessfullyDeployedNotification);

                await RunJobAsync(
                    "Tester Assignment Notification",
                    emailService.SendTesterAssignmentNotification);

                // ---------------------------------------
                // 5. COMPLETION
                // ---------------------------------------

                Console.WriteLine();
                Console.WriteLine("------------------------------------------");
                Console.WriteLine("All email processes completed.");
                Console.WriteLine("------------------------------------------");
            }
            catch (Exception ex)
            {
                Console.WriteLine();
                Console.WriteLine("APPLICATION ERROR:");
                Console.WriteLine(ex.ToString());
            }

            Console.WriteLine();
            Console.WriteLine("Press ENTER to exit...");
            Console.ReadLine();
        }

        // ---------------------------------------
        // EXECUTE EACH EMAIL PROCESS INDEPENDENTLY
        // ---------------------------------------

        private static async Task RunJobAsync(
            string jobName,
            Func<Task> job)
        {
            Console.WriteLine();
            Console.WriteLine("------------------------------------------");
            Console.WriteLine($"Starting: {jobName}");
            Console.WriteLine("------------------------------------------");

            try
            {
                await job();

                Console.WriteLine();
                Console.WriteLine($"{jobName} completed.");
            }
            catch (Exception ex)
            {
                Console.WriteLine();
                Console.WriteLine($"{jobName} FAILED!");
                Console.WriteLine(ex.ToString());
            }
        }
    }
}
