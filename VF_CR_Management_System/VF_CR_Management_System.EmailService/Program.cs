using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using System.Security.Principal;
using VF_CR_Management_System.Business.Authentication;
using VF_CR_Management_System.Business.ChangeRequestHandler;
using VF_CR_Management_System.Business.ConnectionHandler;
using VF_CR_Management_System.Business.DivisionHandler;
using VF_CR_Management_System.Business.EmailHandler;
using VF_CR_Management_System.Business.MastersHandler;
using VF_CR_Management_System.Business.ModuleHandler;
using VF_CR_Management_System.Business.UserHandler;
using VF_CR_Management_System.Business.VendorHandler;
//using VF_CR_Management_System.Bussiness.DocumentTypeHandler;
using VF_CR_Management_System.Data.Context;
using VF_CR_Management_System.Data.Models;

namespace VF_CR_Management_System.EmailService
{
    public class Program
    {
        public static async Task Main(string[] args)
        {

            Console.WriteLine("Welcome to CR Management System Mail Service!");

            try
            {
                var builder = new ConfigurationBuilder();

                Console.WriteLine("Application Base Directory:");
                Console.WriteLine(AppContext.BaseDirectory);

                string configPath = Path.Combine(
                    AppContext.BaseDirectory,
                    "appsettings.json"
                );

                Console.WriteLine("Looking for configuration:");
                Console.WriteLine(configPath);

                if (!File.Exists(configPath))
                {
                    Console.WriteLine("appsettings.json DOES NOT EXIST!");

                    throw new FileNotFoundException(
                        "Configuration file missing.",
                        configPath
                    );
                }

                Console.WriteLine("appsettings.json FOUND!");

                IConfiguration config = new ConfigurationBuilder()
                    .SetBasePath(AppContext.BaseDirectory)
                    .AddJsonFile("appsettings.json", optional: false, reloadOnChange: true)
                    .Build();

                //IConfiguration config = builder.Build();

                var services = new ServiceCollection();

                services.AddSingleton<IHttpContextAccessor, HttpContextAccessor>();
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

                services.AddScoped<IEmailService,
                    VF_CR_Management_System.Business.EmailHandler.EmailService>();

                services.AddScoped<IEmailTemplateRenderer, EmailTemplateRenderer>();
                services.AddScoped<CREmailService>();

                using var serviceProvider = services.BuildServiceProvider();

                Console.WriteLine("Service Provider created.");

                using var scope = serviceProvider.CreateScope();

                var emailService = scope.ServiceProvider.GetRequiredService<CREmailService>();

                Console.WriteLine("CREmailService resolved.");

                await emailService.SendReminder1();

                Console.WriteLine("SendReminder1 completed.");

                await emailService.SendRejectionNotification1();

                Console.WriteLine("SendRejectionNotification1 completed.");
            }
            catch (Exception ex)
            {
                Console.WriteLine("ERROR:");
                Console.WriteLine(ex.ToString());
            }

            Console.WriteLine("Press ENTER to exit...");
            Console.ReadLine();
        }
    }
}

