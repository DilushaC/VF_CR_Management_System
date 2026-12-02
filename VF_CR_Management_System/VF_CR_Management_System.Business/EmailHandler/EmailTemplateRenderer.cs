using VF_CR_Management_System.Business.EmailHandler;
using RazorLight;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading.Tasks;
using VF_CR_Management_System.Data.Models;

namespace VF_CR_Management_System.Business.EmailHandler
{
    public class EmailTemplateRenderer : IEmailTemplateRenderer
    {
        private readonly RazorLightEngine _engine;

        public EmailTemplateRenderer()
        {
            try
            {
                // Use assembly of the layer where templates exist
                var dataLayerAssembly = typeof(EmailRequest).Assembly;
                var loc = dataLayerAssembly.Location;

                var assemblyDirectory = Path.GetDirectoryName(dataLayerAssembly.Location);

                if (string.IsNullOrEmpty(assemblyDirectory))
                {
                    throw new InvalidOperationException(
                        "Could not determine Data Layer assembly location.");
                }

                var templateRoot = Path.Combine(
                    assemblyDirectory,
                    "EmailTemplates"
                );

                Console.WriteLine($"Data Layer Assembly: {dataLayerAssembly.Location}");
                Console.WriteLine($"Template Root: {templateRoot}");

                if (!Directory.Exists(templateRoot))
                {
                    throw new DirectoryNotFoundException(
                        $"EmailTemplates folder not found at: {templateRoot}");
                }

                var templatePath = Path.Combine(
                    templateRoot,
                    "ReminderTemplate.cshtml"
                );

                Console.WriteLine($"Template Path: {templatePath}");
                Console.WriteLine($"Template Exists: {File.Exists(templatePath)}");

                _engine = new RazorLightEngineBuilder()
                    .UseFileSystemProject(templateRoot)
                    .UseMemoryCachingProvider()
                    .EnableDebugMode()
                    .Build();
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException("Failed to initialize RazorLight engine", ex);
            }
        }

        public async Task<string> RenderAsync(string templateName, object model)
        {

            try
            {
                var templateKey = templateName.EndsWith(
                    ".cshtml",
                    StringComparison.OrdinalIgnoreCase)
                        ? templateName
                        : $"{templateName}.cshtml";

                Console.WriteLine($"Rendering template: {templateKey}");

                return await _engine.CompileRenderAsync(
                    templateKey,
                    model
                );
            }
            catch (Exception ex)
            {
                throw;
            }
        }

    }
}
