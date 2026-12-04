using MailKit;
using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.Extensions.Configuration;
using MimeKit;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Mail;
using System.Text;
using System.Threading.Tasks;
using VF_CR_Management_System.Data.Models;
using MailKitSmtpClient = MailKit.Net.Smtp.SmtpClient;

namespace VF_CR_Management_System.Business.EmailHandler
{
    public class EmailService : IEmailService
    {
        private readonly IEmailTemplateRenderer _renderer;
        private readonly IConfiguration _config;

        public EmailService(IEmailTemplateRenderer renderer, IConfiguration config)
        {
            _renderer = renderer;
            _config = config;
        }

        public async Task SendAsync(EmailRequest request)
        {
            var toEmails = request.To.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(e => e.Trim());

            object renderModel = request.CrModel ?? (object)request;

            var body = await _renderer.RenderAsync(request.TemplateName, renderModel);
            var emailMessage = new MimeMessage();
            emailMessage.From.Add(new MailboxAddress(_config["Email:Smtp:Username"], _config["Email:Smtp:From"]));

            foreach (var email in toEmails)
            {
                emailMessage.To.Add(new MailboxAddress(email, email));
            }

            var ccEmails = request.ccEmailsModel ?? Enumerable.Empty<string>();

            foreach (var cc in ccEmails)
            {
                emailMessage.Cc.Add(new MailboxAddress(cc, cc));
            }

            emailMessage.Subject = request.Subject;
            emailMessage.Body = new TextPart("html") { Text = body };

            var smtpHost = _config["Email:Smtp:Host"];
            var smtpPort = int.Parse(_config["Email:Smtp:Port"]);

            using (var client = new MailKitSmtpClient())
            {
                client.CheckCertificateRevocation = false;

                client.Connect(smtpHost, smtpPort, SecureSocketOptions.SslOnConnect);
                client.Authenticate(_config["Email:Smtp:From"], _config["Email:Smtp:Password"]);
                client.Send(emailMessage);
                client.Disconnect(true);
            }

            // No catch here — let CREmailService's own try/catch around SendAsync
            // see the real exception (missing template, bad SMTP creds, etc.)
            // instead of silently losing it to Console.WriteLine.
        }

    }
}
