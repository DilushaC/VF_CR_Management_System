using VF_CR_Management_System.Business.EmailHandler;
using Microsoft.CodeAnalysis;
using RazorLight;
using System;
using System.Collections.Generic;
using System.IO;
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
                    .AddMetadataReferences(GetMetadataReferences().ToArray())
                    .Build();
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException("Failed to initialize RazorLight engine", ex);
            }
        }

        private static List<MetadataReference> GetMetadataReferences()
        {
            var references = new List<MetadataReference>();

            // Every assembly currently loaded in the AppDomain that has a physical
            // location on disk. This is what RazorLight's own entry-assembly lookup
            // fails to do reliably under ASP.NET Core on .NET 6+, so we build the
            // reference set ourselves instead of relying on PreserveCompilationContext
            // (which no longer has any effect in modern SDKs).
            var loadedAssemblies = AppDomain.CurrentDomain.GetAssemblies()
                .Where(a => !a.IsDynamic && !string.IsNullOrWhiteSpace(a.Location));

            foreach (var assembly in loadedAssemblies)
            {
                try
                {
                    references.Add(MetadataReference.CreateFromFile(assembly.Location));
                }
                catch
                {
                    // Some assemblies (e.g. certain native/interop ones) can't be
                    // loaded as metadata references; skip them rather than fail
                    // the whole engine build over one bad assembly.
                }
            }

            return references;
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