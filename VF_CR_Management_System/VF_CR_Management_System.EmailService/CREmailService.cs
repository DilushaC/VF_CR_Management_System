using NETCore.MailKit.Core;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using VF_CR_Management_System.Business.Authentication;
using VF_CR_Management_System.Business.ChangeRequestHandler;
using VF_CR_Management_System.Business.EmailHandler;
using VF_CR_Management_System.Data.Models;

namespace VF_CR_Management_System.EmailService
{
    public class CREmailService
    {
        private readonly VF_CR_Management_System.Business.EmailHandler.IEmailService _emailService;
        private readonly IChangeRequestService _changeRequestService;
        private readonly ADAuthentication _aDAuthentication;

        public CREmailService(VF_CR_Management_System.Business.EmailHandler.IEmailService emailService, IChangeRequestService changeRequestService, ADAuthentication aDAuthentication)
        {
            _emailService = emailService;
            _changeRequestService = changeRequestService;
            _aDAuthentication = aDAuthentication;
        }

        public async Task SendReminder1()
        {
            //var ChangeRequestList = _changeRequestService.getPendingActionList().ToList();
            ////var ccEmails = _policyService.getCcEmails();
            //foreach (var itemQ in ChangeRequestList)
            //{
            //    var toEmailPerson = await _aDAuthentication.GetUserDetailsAD(itemQ.DepartmentOwner);
            //    EmailRequest request = new EmailRequest();
            //    request = new EmailRequest
            //    {
            //        To = toEmailPerson.Email,
            //        AdModel = toEmailPerson,
            //        //To = toEmail,
            //        Subject = "CR Management System | Approval Action Reminder",
            //        //TemplateName = "ReminderTemplate",
            //        TemplateName = "RenewReminderTemplate",
            //        Model = itemQ,
            //        ccEmailsModel = _policyService.getCcEmails(itemQ.Id, "Renewal Reminder").Result
            //                            .Select(a => a.Email)
            //                            .Where(e => !string.IsNullOrWhiteSpace(e))
            //                            .Distinct(StringComparer.OrdinalIgnoreCase)
            //                            .ToList()
            //    };

            //    await _emailService.SendAsync(request);
            //}
            EmailRequest request = new EmailRequest();



            request = new EmailRequest
            {
                To = "nipunish@vallibelfinance.com,dilushac@vallibelfinance.com,kasunperera@vallibelfinance.com",
                Subject = "CR Management System | Approval Action Reminder",
                TemplateName = "RenewReminderTemplate",
            };


            await _emailService.SendAsync(request);
        }


        //public async Task SendReminder2()
        //{
        //    //for (int i = 5; i <= 20;)
        //    //{
        //    var ComplaintList = _policyService.getRenewDuePolicyLists().ToList();
        //    //var ComplaintList = _policyService.getRenewDuePolicyLists(i).ToList();
        //    //var ccEmails = _policyService.getCcEmails();

        //    int days = 5;
        //    foreach (var itemQ in ComplaintList)
        //    {
        //        if (itemQ.RenewalDate == DateOnly.FromDateTime(DateTime.Now).AddDays(-days))
        //        {
        //            var toEmailPerson = await _aDAuthentication.GetUserDetailsAD(itemQ.DepartmentOwner);
        //            EmailRequest request = new EmailRequest();
        //            request = new EmailRequest
        //            {
        //                To = toEmailPerson.Email,
        //                AdModel = toEmailPerson,
        //                //To = toEmail,
        //                Subject = "POLICY & PROCEDURE HUB | Policy Renewal Reminder",
        //                TemplateName = "RenewReminderTemplate",
        //                Model = itemQ,
        //                ccEmailsModel = _policyService.getCcEmails(itemQ.Id, "Renewal Reminder").Result
        //                                    .Select(a => a.Email)
        //                                    .Where(e => !string.IsNullOrWhiteSpace(e))
        //                                    .Distinct(StringComparer.OrdinalIgnoreCase)
        //                                    .ToList()
        //            };
        //            await _emailService.SendAsync(request);
        //        }
        //        days += 5;
        //        //i += 5;
        //    }
        //    //}
        //}

        //public async Task SendReminder3()
        //{
        //    var ComplaintList = _policyService.getExpiredPolicyLists().ToList();
        //    //var ccEmails = _policyService.getCcEmails();
        //    foreach (var itemQ in ComplaintList)
        //    {
        //        var toEmailPerson = await _aDAuthentication.GetUserDetailsAD(itemQ.DepartmentOwner);
        //        EmailRequest request = new EmailRequest();
        //        request = new EmailRequest
        //        {
        //            To = toEmailPerson.Email,
        //            AdModel = toEmailPerson,
        //            //To = toEmail,
        //            Subject = "POLICY & PROCEDURE HUB | Policy Expiration Reminder",
        //            TemplateName = "ExpirReminderTemplate",
        //            Model = itemQ,
        //            ccEmailsModel = _policyService.getCcEmails(itemQ.Id, "Expiry Reminder").Result
        //                                .Select(a => a.Email)
        //                                .Where(e => !string.IsNullOrWhiteSpace(e))
        //                                .Distinct(StringComparer.OrdinalIgnoreCase)
        //                                .ToList()
        //        };
        //        await _emailService.SendAsync(request);
        //    }

        //}
    }
}
