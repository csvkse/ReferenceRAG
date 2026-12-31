using Microsoft.Extensions.DependencyInjection;
using ReferenceRAG.Business.Features.Ocr;
using ReferenceRAG.Core.Extensions;
using ReferenceRAG.Core.Features.Ocr.Domain;
using ReferenceRAG.Core.Services;
using ReferenceRAG.Service.Services;
using ReferenceRAG.Storage.Extensions;

namespace ReferenceRAG.Business.Composition;

public static class BusinessComposition
{
    public static IServiceCollection AddRagBusiness(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton<ConfigManager>();
        services.AddSingleton<ReferenceRAG.Infrastructure.Features.Database.DataDirectoryLease>();
        services.AddRagStorage().AddChunking().AddModelManagement().AddFileMonitor()
            .AddSearch().AddIndexingPipeline();
        services.AddSingleton<ReferenceRAG.Core.Features.Workflows.IWorkflowHandler, ReferenceRAG.Business.Features.Workflows.ScopedAiAnalysisWorkflowHandler>();
        services.AddSingleton<ReferenceRAG.Core.Features.Workflows.IWorkflowHandler, ReferenceRAG.Business.Features.Workflows.KbSyncWorkflowHandler>();
        services.AddSingleton<ReferenceRAG.Core.Features.Workflows.IWorkflowHandler, ReferenceRAG.Business.Features.Workflows.BookPipelineWorkflowHandler>();
        services.AddSingleton<ReferenceRAG.Business.Features.Workflows.IEntityCensusService, ReferenceRAG.Business.Features.Workflows.EntityCensusService>();
        services.AddSingleton<ReferenceRAG.Core.Features.Workflows.IWorkflowHandler, ReferenceRAG.Business.Features.Workflows.EntityCensusWorkflowHandler>();
        services.AddSingleton<ReferenceRAG.Business.Features.Workflows.ICodeCallGraphService, ReferenceRAG.Business.Features.Workflows.CodeCallGraphService>();
        services.AddSingleton<ReferenceRAG.Business.Features.Workflows.IDomainIntelligenceService, ReferenceRAG.Business.Features.Workflows.DomainIntelligenceService>();
        services.AddSingleton<ReferenceRAG.Core.Features.Workflows.IWorkflowHandler, ReferenceRAG.Business.Features.Workflows.DomainAnalysisWorkflowHandler>();
        services.AddSingleton<ReferenceRAG.Business.Features.Workflows.ISeededLinkageService, ReferenceRAG.Business.Features.Workflows.SeededLinkageService>();
        services.AddSingleton<ReferenceRAG.Core.Features.Workflows.IWorkflowHandler, ReferenceRAG.Business.Features.Workflows.SeededLinkageWorkflowHandler>();
        services.AddHttpClient();
        services.AddSingleton<MafChatService>();
        services.AddSingleton<IOcrEngineAdapter, LocalVlmOcrAdapter>();
        return services;
    }
}
