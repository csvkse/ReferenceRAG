using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace ReferenceRAG.Core.Services;

/// <summary>
/// MCP 工具单项元数据（叶子节点）。
///
/// 除权限所需的 <paramref name="RiskLevel"/> / <paramref name="ModuleCode"/> 外，
/// 这里同时是**工具提示词（协议 description）的唯一事实源**：
/// <paramref name="Description"/> 是用途，<paramref name="WhenToUse"/> 说明何时该用，
/// <paramref name="UseInstead"/> 说明什么情况下改用哪个邻居工具，
/// <paramref name="Limits"/> 写清数量上限与截断行为。
/// SDK 侧通过 Metadata["DescriptionOverride"] 读取合成结果，避免与 [Description] 特性维护两份。
/// </summary>
public sealed record McpToolCatalogItem(
    string Name,
    string Description,
    string RiskLevel, // "Read", "Execute", "Dangerous"
    string ModuleCode, // 归属的业务模块代号，如 "search", "files", "sources", "index", "system"
    string? WhenToUse = null,
    string? UseInstead = null,
    string? Limits = null,
    string? RequiredScope = null
)
{
    /// <summary>合成后的协议描述：用途 + 何时用 + 用邻居 + 上限。</summary>
    public string ComposePrompt()
    {
        var parts = new[] { Description, WhenToUse, UseInstead, Limits };
        return string.Join(" ", parts.Where(p => !string.IsNullOrWhiteSpace(p)));
    }
}

/// <summary>
/// REST API 二级动作作用域元数据（模块下的细粒度动作授权节点）。
/// </summary>
public sealed record RestActionCatalogItem(
    string Scope,
    string Name,
    string Description,
    string RiskLevel = "Read",
    string? RouteHint = null
);

/// <summary>
/// 业务功能模块与 MCP 二级树状目录（分类节点，组合模式 Composite Pattern）
/// 统一管理业务领域模块、协议支持标记（API/MCP）、REST 二级动作权限及旗下工具集，支持前端统一联动授权与权限决断
/// </summary>
public sealed record McpCategoryCatalog(
    string Key,
    string Name,
    string Description,
    List<McpToolCatalogItem> Tools,
    string ModuleCode,
    bool SupportsApi = true,
    bool SupportsMcp = true,
    List<RestActionCatalogItem>? RestActions = null
);

/// <summary>
/// 业务模块与 MCP 工具统一目录注册中心（单例事实来源 Single Source of Truth）
/// 对齐 WebToolForLinux 架构规范：
/// 1. 按业务领域功能模块划分父节点；
/// 2. 同时标明 REST API 与 MCP 协议支持属性；
/// 3. 所有 MCP 工具明确挂载于对应业务模块下，实现按模块统一授权与级联权限决断。
/// </summary>
public static class McpCatalogRegistry
{
    private static readonly List<McpCategoryCatalog> Categories = new()
    {
        new McpCategoryCatalog(
            "chat",
            "💬 对话与大模型问答 (Chat)",
            "大模型对话生成、流式会话交互与多轮上下文管理（REST: /v1/chat/completions, /api/chat）",
            new List<McpToolCatalogItem>(),
            ModuleCode: "chat",
            SupportsApi: true,
            SupportsMcp: false,
            RestActions: new List<RestActionCatalogItem>
            {
                new("chat:read", "会话只读与能力查询", "查看聊天能力、上下文占用与会话工具清单", "Read", "GET /api/chat/capabilities, GET /api/chat/tools, GET /api/chat/config"),
                new("chat:completions", "对话补全与流式生成", "执行 OpenAI / MAF 多轮流式问答、管理会话及保存配置", "Execute", "POST /v1/chat/completions, POST /api/chat/stream, POST/DELETE /api/chat/sessions")
            }
        ),

        new McpCategoryCatalog(
            "search",
            "🔍 知识检索与语义嵌入 (Search)",
            "语义/混合检索、有据问答、图谱遍历、向量计算、重排与语义评测（REST: /api/ai, /api/knowledge-base-search, /api/knowledge-answers, /v1/embeddings, /v1/rerank; MCP: 搜索工具）",
            new List<McpToolCatalogItem>
            {
                new("KnowledgeSearch", "知识库通用检索（统一入口）。支持通用语义理解、精准代码/关键词匹配与多路混合检索。默认 auto 模式会自动依据查询特征和知识库规格智能决策最优策略。",
                    "Read", "search",
                    WhenToUse: "在知识库中进行任何内容检索时的首选主力工具。可指定 mode 参数切换 auto / hybrid / semantic / lexical。",
                    UseInstead: "只想按行通读已知文件时用 read_note_content；已知文档想看大纲用 get_note_outline。",
                    Limits: "topK 默认 5，建议 1-20，上限 50；返回切片正文按 500 字截断。"),
                new("ReadEvidence", "批量回读已验证证据正文与精确行号范围（支持版本校验）。",
                    "Read", "search",
                    WhenToUse: "在 knowledge_search 获得 citationRef 后，需要读取完整切片正文或校验切片版本时使用。",
                    UseInstead: "只想按行通读已知文件时用 read_note_content。",
                    Limits: "citations 单次最多 50 项。"),
                new("SemanticSearch", "在知识库中执行向量语义搜索，基于自然语言查找相关文档片段。",
                    "Read", "search",
                    WhenToUse: "适合问「是什么 / 为什么 / 怎么理解」这类概念性或描述性问题。",
                    UseInstead: "要精确匹配错误码、函数名、配置项请改用 lexical_search；既要语义又要精确命中改用 hybrid_search；已在明确知识库内检索用 knowledge_base_search。",
                    Limits: "topK 默认 5，上限 50（超出按 50 处理）；返回切片正文按 500 字截断。"),
                new("KnowledgeBaseDrillDown", "展开某个知识库切片的完整正文（按 chunkId，或按 documentId + 序号批量取）。",
                    "Read", "search",
                    WhenToUse: "检索结果正文被截断、需要看完整片段时使用。",
                    UseInstead: "只想确认某 chunkId 属于哪个文件用 get_document_info；想看整个文件用 read_note_content。",
                    Limits: "documentId 模式的 limit 默认 20。"),
                new("LexicalSearch", "在知识库中执行免向量词法搜索，按关键词字面匹配。",
                    "Read", "search",
                    WhenToUse: "要在知识库里查找精确词汇、错误码、API 名、函数名、配置键等字面命中时使用（返回知识库切片，不读源码文件）。",
                    UseInstead: "要到源码或文件正文里搜（按文件路径/目录范围）改用 search_file_content；自然语言问题用 semantic_search；两者都要用 hybrid_search。",
                    Limits: "topK 默认 5，上限 50；返回切片正文按 500 字截断。"),
                new("KnowledgeBaseSearch", "在指定知识库中执行跨库多路召回与 RRF 融合检索。",
                    "Read", "search",
                    WhenToUse: "已确认目标知识库 ID、要在指定库里搜索内容时使用（例如只在 Notes 库里搜）。",
                    UseInstead: "不指定库、要在全部已启用库中检索改用 semantic_search / hybrid_search / lexical_search。",
                    Limits: "topK 默认 5，上限 50（超出按 50 处理）；结果超 40 万字符直接拒绝并提示收窄。"),
                new("HybridSearch", "混合搜索：BM25 关键词精确匹配 + 向量语义召回，双路 RRF 融合。",
                    "Read", "search",
                    WhenToUse: "既要精确匹配又要语义理解时使用（问题里既有专有名词又有概念描述）；纯概念用 semantic_search，纯字面用 lexical_search。",
                    UseInstead: "纯概念问题用 semantic_search（更省一次词法开销）；纯字面匹配用 lexical_search。",
                    Limits: "topK 默认 5，上限 50；返回切片正文按 500 字截断。"),
                new("RerankResults", "对给定候选文档列表按与查询的相关性做深度重排并打分。",
                    "Read", "search",
                    WhenToUse: "已经有候选文档、需要二次精排（比如检索结果太多或排序可疑）时使用。",
                    UseInstead: "还没有候选时先用 semantic_search / hybrid_search 拿结果。",
                    Limits: "topK 默认 5；单次调用有 8000 字符级开销，候选过多时先裁剪。"),
                new("EmbedText", "将单段文本转换为向量表示，返回维度、范数与部分分量预览。",
                    "Read", "search",
                    WhenToUse: "需要文本向量本身（做相似度外的自定义计算或诊断嵌入模型）时使用。",
                    UseInstead: "只是比较两段文本相似度请用 calculate_similarity（内部一次完成，无需自己算）；批量转换用 embed_batch。",
                    Limits: "单段上限 8000 字符，超限返回 too_large。"),
                new("CalculateSimilarity", "计算两段文本的语义余弦相似度，返回 0–1 分数与文字解释。",
                    "Read", "search",
                    WhenToUse: "判断两段文本语义是否接近、做去重或匹配校验时使用。",
                    UseInstead: "需要向量本身用 embed_text；需要检索候选用 semantic_search。",
                    Limits: "两段文本各自上限 8000 字符。"),
                new("EmbedBatch", "批量将多段文本转换为向量表示。",
                    "Read", "search",
                    WhenToUse: "一次要处理多条文本、需要向量本身时使用。",
                    UseInstead: "只有一条请用 embed_text；只要相似度请用 calculate_similarity。",
                    Limits: "单条上限 8000 字符；批量条数建议不超过 32。"),
                new("GraphSearch", "从指定图谱节点出发遍历关联网络（文档/实体/章节）与关系边。",
                    "Read", "search",
                    WhenToUse: "已知节点 ID（可由 graph_search_by_title 获取），扩展关联实体与文档时使用。",
                    UseInstead: "仅知名称用 graph_search_by_title；多锚点交集用 graph_subgraph。",
                    Limits: "depth 1–3（默认1）；maxNodes 默认40（上限120），maxEdges 默认80（上限300）。",
                    RequiredScope: "search:graph"),
                new("GraphSearchByTitle", "按名称/标题模糊检索图谱节点（文档/人名/地名/机构/术语/章节）。",
                    "Read", "search",
                    WhenToUse: "已知实体名或文档标题片段，需要获取节点 ID 与所属库时使用。",
                    UseInstead: "已有节点 ID 用 graph_search；先探规模用 graph_stats。",
                    Limits: "limit 默认10，上限50；支持 types 过滤。",
                    RequiredScope: "search:graph"),
                new("GraphStats", "获取知识图谱规模与节点构成统计（文档/章节/实体/边数）。",
                    "Read", "search",
                    WhenToUse: "图谱检索前探测目标库是否已建图谱及规模。",
                    UseInstead: "查找具体节点用 graph_search_by_title。",
                    Limits: "仅返回聚合统计与逐库明细。",
                    RequiredScope: "search:graph"),
                new("GraphDocumentEntities", "获取指定文档的 NER 实体清单（图谱优先，未建库时实时 Jieba NER 兜底）。",
                    "Read", "search",
                    WhenToUse: "已知文档路径，快速提取人物/地名/机构/术语时使用。",
                    UseInstead: "读原文用 read_note_content；看大纲用 get_note_outline。",
                    Limits: "limit 默认40，上限100；实时兜底扫描前512KB且频次≥2。",
                    RequiredScope: "search:graph"),
                new("GraphSubgraph", "围绕多个锚点节点抽取合并关联子图，发现多实体共同联系。",
                    "Read", "search",
                    WhenToUse: "需同时分析2个及以上实体的交集或关联路径时使用。",
                    UseInstead: "单锚点遍历用 graph_search。",
                    Limits: "nodeIds 最多10个；depth 1–2；maxNodes 默认60（上限150），maxEdges 默认120（上限300）。",
                    RequiredScope: "search:graph")
            },
            ModuleCode: "search",
            SupportsApi: true,
            SupportsMcp: true,
            RestActions: new List<RestActionCatalogItem>
            {
                new("search:read", "知识检索、有据问答与向量/重排调用", "执行 AI 检索、跨库单轨搜索、知识问答、证据回读与嵌入/重排接口", "Read", "POST /api/ai/*, POST /api/knowledge-base-search, POST /api/knowledge-answers, /v1/embeddings, /v1/rerank*"),
                new("search:graph", "知识图谱只读浏览与子图分析", "查询图谱视图、节点、邻域遍历、多实体子图、统计与文档实体清单", "Read", "/api/graph/view|node|neighbors|search|subgraph|stats|document-entities"),
                new("search:benchmark", "语义、重排与构图基准评测台", "运行短/长文本语义调试、重排打分测试、图谱构图及 NER 治理基准评测", "Execute", "/api/semantictest/*, /api/reranktest/*, POST /api/graph/benchmark, POST /api/ner-curation/benchmark")
            }
        ),

        new McpCategoryCatalog(
            "files",
            "📄 文件系统与文本阅读 (Files)",
            "知识源物理文件浏览、流式行阅读、Markdown 大纲与 Agent 正则/文本检索（REST: /api/FileSystem; MCP: 文件探索工具）",
            new List<McpToolCatalogItem>
            {
                new("GetFileTree", "获取指定数据源或子目录下的文件与目录层级树。",
                    "Read", "files",
                    WhenToUse: "需要从头浏览某个数据源/目录的结构、定位笔记位置时使用。",
                    UseInstead: "已知文件名模式要找文件用 find_files_by_pattern；要按内容检索用 search_file_content。",
                    Limits: "单次返回当前目录一层（条目最多 500）；深目录请逐层传 subPath。"),
                new("ReadNoteContent", "流式按行范围读取指定笔记的正文。",
                    "Read", "files",
                    WhenToUse: "已知文件路径、要按行号范围读取正文（如第 10 到 20 行）时使用；大文件分段读可避免 Token 爆仓。",
                    UseInstead: "只要大纲标题用 get_note_outline；要按内容搜文件用 search_file_content；要拿知识库切片用 knowledge_base_drill_down。",
                    Limits: "endLine 默认 200，传 -1 或大值读至末尾，单次最大 2MB。"),
                new("GetNoteOutline", "解析 Markdown 大纲（H1–H6 标题树与行号）、Frontmatter 与分块索引状态。",
                    "Read", "files",
                    WhenToUse: "要看这篇文档的大纲、标题层级有哪些（H1–H6 与行号），或先了解章节结构再决定读哪一段时使用。",
                    UseInstead: "已经知道行范围要读正文请用 read_note_content。",
                    Limits: "单文件；返回标题树，不返回正文。"),
                new("SearchFileContent", "在知识库或源码工程中执行关键字/正则内容检索，返回带行号的匹配上下文。",
                    "Read", "files",
                    WhenToUse: "在文件正文里精确查找函数、变量、配置项、错误码、TODO 时使用（类似 ripgrep）。",
                    UseInstead: "只找文件路径不读内容用 find_files_by_pattern；要语义相似片段用 semantic_search。",
                    Limits: "maxMatches 默认 50、上限 500（超出按 500）；contextLines 0–5。"),
                new("FindFilesByPattern", "按通配符模式定位数据源中的文件路径（零内容读取）。",
                    "Read", "files",
                    WhenToUse: "知道文件名或扩展名模式（如 *.md、*architecture*.cs），只要路径列表时使用。",
                    UseInstead: "要在文件内容里搜关键词用 search_file_content；要看目录层级用 get_file_tree。",
                    Limits: "maxResults 默认 100、上限 500（超出按 500，响应回显生效值）。")
            },
            ModuleCode: "files",
            SupportsApi: true,
            SupportsMcp: true,
            RestActions: new List<RestActionCatalogItem>
            {
                new("files:read", "只读文件浏览、行阅读与大纲检索", "浏览目录、按行/范围读取文件正文、正则搜源码、大纲解析与下载", "Read", "GET /api/filesystem/browse|read-text|read-range|metadata|outline|find-files|download*, POST /api/filesystem/search"),
                new("files:write", "文件写入、上传与目录变更", "新建目录、在线保存文本、移动重命名删除及上传文件", "Dangerous", "POST /api/filesystem/mkdir|write-text|content|action|upload")
            }
        ),

        new McpCategoryCatalog(
            "ocr",
            "👁️ 通用多模态 OCR 识别 (OCR)",
            "支持端侧 RapidOCR 与云端/本地 VLM、自定义预处理与识别参数、命名预设及外部图片/PDF 识别（REST: /api/ocr; MCP: OCR 工具）",
            new List<McpToolCatalogItem>
            {
                new("OcrRecognizeImage", "对外部或数据源图片执行通用自定义参数 OCR 文字识别与排版提取（支持文件路径、Base64 与受控 HTTPS 图片链接）。",
                    "Execute", "ocr",
                    WhenToUse: "需要从截图、外部链接图片、票据或扫描图片中提取文字、表格 Markdown 或按自定义指令抽取结构化内容时使用。",
                    UseInstead: "不确定可用引擎或参数预设时先调用 ocr_list_profiles；读纯文本笔记用 read_note_content。",
                    Limits: "单图上限 10 MB；默认不返回坐标框以节省上下文，需要定位时传 includeBoxes=true。",
                    RequiredScope: "ocr:recognize"),
                new("OcrListProfiles", "查询当前可用 OCR 引擎（端侧 ONNX / 云端 VLM / 本地 VLM）、熔断健康状态及内置/自定义参数预设清单。",
                    "Read", "ocr",
                    WhenToUse: "首次调用 ocr_recognize_image 或需要选择特定场景预设（如票据增强、高清扫描、表格提取）时使用。",
                    UseInstead: "直接执行图片识别请用 ocr_recognize_image。",
                    Limits: "无参。",
                    RequiredScope: "ocr:read")
            },
            ModuleCode: "ocr",
            SupportsApi: true,
            SupportsMcp: true,
            RestActions: new List<RestActionCatalogItem>
            {
                new("ocr:read", "只读查询 OCR 能力、预设与任务状态", "查询可用引擎、熔断健康状态、预设参数及任务进度", "Read", "GET /api/ocr/capabilities|profiles|status|jobs/{id}|packages"),
                new("ocr:recognize", "执行通用图片/批处理/异步 OCR 识别", "发起单图/批量/异步 PDF 识别，或触发知识库文档按需 OCR（需同时具备 index:write）", "Execute", "POST /api/ocr/recognize|/recognize/batch|/jobs|/jobs/{id}/cancel"),
                new("ocr:profiles:write", "新增、编辑与删除 OCR 参数预设", "持久化维护自定义 OCR 参数预设模板", "Dangerous", "PUT/DELETE /api/ocr/profiles/{id}")
            }
        ),

        new McpCategoryCatalog(
            "bookshelves",
            "📚 快速书架 (Bookshelves)",
            "托管只增删书架管理、受控书籍上传/导入/删除、单书调参、切片、向量化、单书图谱与快速验证（REST: /api/bookshelves; MCP: bookshelf_* 工具）",
            new List<McpToolCatalogItem>
            {
                new("BookshelfList", "列出所有快速书架及其统计摘要（书本数、切片数、向量数、图谱数、上传上限与允许格式）。",
                    "Read", "bookshelves",
                    WhenToUse: "需要获取书架 ID、查看书架默认配置或上传限制时先调用此工具。",
                    UseInstead: "查看普通外部文件夹知识库请用 knowledge_base_list。",
                    Limits: "仅返回当前密钥有权访问的书架。",
                    RequiredScope: "bookshelves:read"),
                new("BookshelfManage", "创建、修改或删除快速书架（action: create / update / delete）。",
                    "Execute", "bookshelves",
                    WhenToUse: "需要新建书架、修改书架默认切片或向量模型规格时使用；delete 需显式传 confirm=true 且密钥具备 bookshelves:delete。",
                    UseInstead: "操作书架内的单本书籍请用 bookshelf_add_book / bookshelf_delete_book。",
                    Limits: "删除书架将级联删除其下全部文件、切片、向量与图谱；若存在活跃任务返回冲突。",
                    RequiredScope: "bookshelves:write"),
                new("BookshelfListBooks", "列出指定书架内的书籍列表（支持分页与搜索），或传 bookId 获取单书详情与有效配置。",
                    "Read", "bookshelves",
                    WhenToUse: "需要获取 bookId 或查看每本书的解析、切片、向量化、图谱状态时使用。",
                    UseInstead: "查看切片内容采样与就绪报告用 bookshelf_verify_book；搜书内正文用 knowledge_search。",
                    Limits: "pageSize 默认 50，上限 200。",
                    RequiredScope: "bookshelves:read"),
                new("BookshelfAddBook", "向指定书架添加书籍，支持三选一：content（纯文本/Markdown）、localPath（受权源目录内文件流式导入）、contentBase64（小文件 ≤5 MiB）。",
                    "Execute", "bookshelves",
                    WhenToUse: "需要把文本、受权目录里的 PDF/EPUB/DOCX/MD 或小文件导入书架时使用；可设 autoProcess=none|chunk|chunk_embed|full。",
                    UseInstead: "超过 5 MiB 的大文件请走 REST POST /api/bookshelves/{id}/books（multipart，默认上限 200 MiB）。",
                    Limits: "同名文件默认 conflictPolicy=prompt 返回冲突及 suggestedFileName，需改传 rename 或 replace。",
                    RequiredScope: "bookshelves:write"),
                new("BookshelfDeleteBook", "从书架中双删单本书籍（同步清理数据库索引、图谱节点与托管磁盘文件）。",
                    "Dangerous", "bookshelves",
                    WhenToUse: "需要彻底移除书架内某本书时使用；不可撤销。",
                    Limits: "若该书架存在进行中的后台写作业返回冲突。",
                    RequiredScope: "bookshelves:delete"),
                new("BookshelfUpdateBookConfig", "调整单本书籍的覆写配置（切片规格、内联 Token/Overlap、OCR 与页范围、图谱策略与档位），或 resetToShelfDefault=true 恢复默认。",
                    "Execute", "bookshelves",
                    WhenToUse: "需要针对单本书微调切片或 OCR/图谱参数后再执行处理时使用。",
                    Limits: "严禁单书切换向量模型（embeddingSpecId）；如需换模型请创建新书架。",
                    RequiredScope: "bookshelves:write"),
                new("BookshelfProcessBook", "对单本书籍执行快速处理（action: chunk / embed / graph / all）。",
                    "Execute", "bookshelves",
                    WhenToUse: "上传或调整单书配置后，按需执行快速切片、向量化（Embedding）、单书知识图谱构建或一键全流程。",
                    UseInstead: "检验处理结果覆盖率用 bookshelf_verify_book；搜书内正文用 knowledge_search。",
                    Limits: "纯词法书架不支持 embed；all 在纯词法书架上会自动跳过 embed。",
                    RequiredScope: "bookshelves:write"),
                new("BookshelfVerifyBook", "对单本书籍执行快速验证，返回可检索就绪状态、切片/Token 统计、向量覆盖率、图谱节点数、预警信息与切片采样。",
                    "Read", "bookshelves",
                    WhenToUse: "完成切片、向量化或图谱构建后，检查单书是否达到可检索状态或排查失败原因。",
                    UseInstead: "执行内容检索验证用 knowledge_search（传 knowledgeBaseIds + documentIds）。",
                    Limits: "默认采样前 8 个切片（每片预览 240 字）。",
                    RequiredScope: "bookshelves:read")
            },
            ModuleCode: "bookshelves",
            SupportsApi: true,
            SupportsMcp: true,
            RestActions: new List<RestActionCatalogItem>
            {
                new("bookshelves:read", "只读查看快速书架与书籍", "查看书架清单、书籍列表、单书详情与快速验证报告", "Read", "GET /api/bookshelves*"),
                new("bookshelves:write", "维护书架、上传与单书处理", "创建/修改书架、上传/导入书籍、单书调参、切片、向量化与建图", "Execute", "POST/PUT /api/bookshelves*"),
                new("bookshelves:delete", "删除书架或书籍", "永久删除书架或其下书籍（同步清理 DB、图谱与物理文件）", "Dangerous", "DELETE /api/bookshelves*")
            }
        ),

        new McpCategoryCatalog(
            "sources",
            "📁 知识源与知识库管理 (Sources & KB)",
            "知识源路径、物理隔离知识库、连接器与嵌入/切片规格管理（REST: /api/sources, /api/knowledge-bases, /api/paths; MCP: 数据源工具）",
            new List<McpToolCatalogItem>
            {
                new("ListSources", "列出所有已配置的知识库数据源及其索引统计（计数取自各库 kb.db 物理事实源）。",
                    "Read", "sources",
                    WhenToUse: "第一次接触这个服务时先调它：拿到有哪些数据源、每个源多少文件多少分块；所有文件类工具的 sourceName 都必须来自这里。需要知道有哪些源、各自规模时使用。",
                    UseInstead: "只要知识库清单（不要源路径）用 knowledge_base_list；要看某个源的详情用 get_source_info。",
                    Limits: "每个源回显文件数与分块数；scoped 时不属于目标库的源计数为 0。"),
                new("KnowledgeBaseList", "列出已注册的物理隔离知识库（ID、名称、配置代次、绑定的嵌入规格）。",
                    "Read", "sources",
                    WhenToUse: "需要确认系统里有几个知识库、各自叫什么，或需要知识库 ID 去限定检索范围时使用。",
                    UseInstead: "需要数据源路径或文件计数用 list_sources。",
                    Limits: "无参。"),
                new("GetSourceInfo", "获取指定数据源的路径状态、文档/分块计数、物理文件数与总大小。",
                    "Read", "sources",
                    WhenToUse: "需要确认某个源还在不在、有多大、索引到哪了时使用。",
                    UseInstead: "只想看所有源的概览用 list_sources；要看索引健康度用 get_index_status。",
                    Limits: "单源；sourceName 必须来自 list_sources。"),
                new("GetSystemStats", "获取整体系统统计：配置概览、Embedding 模型参数、搜索与重排配置、按库汇总的索引统计。",
                    "Read", "sources",
                    WhenToUse: "排查配置问题或确认当前用的是哪个模型/参数时使用。",
                    UseInstead: "只要逐库分块/向量数字用 get_index_status；只要服务版本用 get_service_info。",
                    Limits: "无参；结果含配置快照，可能较大。")
            },
            ModuleCode: "sources",
            SupportsApi: true,
            SupportsMcp: true,
            RestActions: new List<RestActionCatalogItem>
            {
                new("sources:read", "只读查看知识源、知识库与规格列表", "查看光源、路径目录、知识库清单、连接器与 Embedding/Chunking 规格", "Read", "GET /api/sources*, GET /api/paths, GET /api/knowledge-bases, .../connectors|specs"),
                new("sources:write", "维护数据源、知识库、连接器与规格配置", "创建/修改/启停/删除数据源、知识库、连接器及嵌入/切片规格", "Dangerous", "POST/PUT/PATCH/DELETE /api/sources*, /api/knowledge-bases*")
            }
        ),

        new McpCategoryCatalog(
            "index",
            "⚡ 索引、切片与图谱维护 (Index)",
            "向量/BM25/图谱构建、文档切片维护、知识库任务队列及词法修复（REST: /api/index, /api/bm25index, /api/jobs, /api/graph/rebuild; MCP: 索引工具）",
            new List<McpToolCatalogItem>
            {
                new("GetIndexStatus", "获取当前索引状态，按物理知识库逐库统计分块数、文档数、向量数。",
                    "Read", "index",
                    WhenToUse: "确认索引是否建完，或检索结果为空、需要排查索引问题时使用。",
                    UseInstead: "要看具体文件清单用 list_files；要看系统配置用 get_system_stats。",
                    Limits: "无参；30 秒缓存，首调较慢。"),
                new("GetDocumentInfo", "按切片 ID 反查它属于哪个文件：返回内容片段、行号与所属文件路径。",
                    "Read", "index",
                    WhenToUse: "已知 chunkId、需要定位它来自哪个文件/哪几行时使用。",
                    UseInstead: "要看完整正文用 knowledge_base_drill_down；要列文件清单用 list_files。",
                    Limits: "必须同时传 knowledgeBaseId；正文按 500 字截断。"),
                new("ListFiles", "列出知识库中已索引的文件（文档 ID、路径、切片数），支持 connectorId 精确过滤或 pathKeyword 路径子串过滤（可叠加）。",
                    "Read", "index",
                    WhenToUse: "需要列出某个知识库或连接器下有哪些文件（文件名、切片数）时使用；要的是知识库清单本身请用 knowledge_base_list。",
                    UseInstead: "要看知识库清单本身（ID/名称）用 knowledge_base_list；要看物理目录树用 get_file_tree（读磁盘）；要按内容检索用 search_file_content。",
                    Limits: "limit 默认 20；未知 connectorId 直接报 connector_not_found；响应回显 appliedFilters/totalMatched/truncated。"),
                new("GraphUpsertNode", "新增或修正图谱实体节点。",
                    "Execute", "index",
                    WhenToUse: "人工补充或修正实体节点。",
                    Limits: "需传 knowledgeBaseId、title、type。",
                    RequiredScope: "index:write"),
                new("GraphUpsertEdge", "在指定知识库图谱中新增或修正两个节点间的关系边。",
                    "Execute", "index",
                    WhenToUse: "需要人工建立或修正知识图谱节点间的关联边时使用。",
                    UseInstead: "只读遍历关系用 graph_search。",
                    Limits: "必须传 knowledgeBaseId、fromId 与 toId；受 index:write 权限管控。",
                    RequiredScope: "index:write"),
                new("GraphCurateEntities", "批量写入停用词、别名与白名单规则。",
                    "Execute", "index",
                    WhenToUse: "批量屏蔽噪声词或归并实体。",
                    Limits: "支持全局或指定知识库。",
                    RequiredScope: "index:write")
            },
            ModuleCode: "index",
            SupportsApi: true,
            SupportsMcp: true,
            RestActions: new List<RestActionCatalogItem>
            {
                new("index:read", "只读查看索引摘要、文档/切片与任务状态", "查看索引分布、KB 文档与切片、漂移检查、对账事件、活跃/历史任务及 NER 治理规则", "Read", "GET /api/index*, GET /api/bm25index/summary, GET /api/jobs*, GET /api/ner-curation/*"),
                new("index:write", "执行索引构建、文档切片、任务控制与图谱更新", "触发全量/增量重建、重切片、词法修复、任务取消清理、图谱节点边写入及 NER 规则治理", "Dangerous", "POST/PUT/DELETE /api/index*, /api/jobs*, /api/ner-curation/*, .../reindex|rechunk")
            }
        ),

        new McpCategoryCatalog(
            "models",
            "🧠 模型调度与管理 (Models)",
            "本地与云端模型运行时状态、显存驻留、OpenAI /v1/models 发现、OCR 模型包及服务商管理（REST: /api/models, /v1/models, /api/ocr/packages）",
            new List<McpToolCatalogItem>(),
            ModuleCode: "models",
            SupportsApi: true,
            SupportsMcp: false,
            RestActions: new List<RestActionCatalogItem>
            {
                new("models:read", "只读查询模型列表、运行时状态与可用模型包", "查看本地/云端模型列表、下载进度、展示名称及 /v1/models", "Read", "GET /api/models*, GET /v1/models*, POST /api/models/remote-models|probe*"),
                new("models:write", "模型切换、下载、卸载与服务商配置维护", "切换模型、下载/转换/删除模型与 OCR 权重包、配置外部 Provider", "Dangerous", "POST/PUT/DELETE /api/models/* 变更操作, POST /api/ocr/packages/*/download")
            }
        ),

        new McpCategoryCatalog(
            "system",
            "🛠 系统监控与运维 (System)",
            "系统健康指标、GPU 显存调度、告警规则、日志审计、平台能力与 API Key 治理（REST: /api/system, /api/gpu, /api/settings, /api/logs, /api/apikeys; MCP: 连通性测试）",
            new List<McpToolCatalogItem>
            {
                new("Ping", "测试 MCP 通道双向连通性，返回 pong。",
                    "Read", "system",
                    WhenToUse: "只是确认服务是否活着、通道是否通时使用（最快的一次往返）。",
                    UseInstead: "要看版本与服务信息用 get_service_info；要看模型与配置用 get_system_stats。",
                    Limits: "无参，无外部依赖。"),
                new("GetServiceInfo", "获取 ReferenceRAG MCP 服务的名称、版本、传输方式与端点。",
                    "Read", "system",
                    WhenToUse: "需要确认服务版本或接入端点时使用。",
                    UseInstead: "只是探活请用 ping（更轻）；要看模型配置用 get_system_stats。",
                    Limits: "无参。")
            },
            ModuleCode: "system",
            SupportsApi: true,
            SupportsMcp: true,
            RestActions: new List<RestActionCatalogItem>
            {
                new("system:read", "只读监控系统状态、GPU 显存、日志与性能追踪", "查看系统/索引指标、告警规则、GPU Session、日志内容及基础性能统计", "Read", "GET /api/system*, GET /api/gpu/memory|sessions, GET /api/settings*, GET /api/logs*"),
                new("system:write", "系统设置保存、显存释放、告警配置与服务运维", "保存系统配置、释放 GPU 显存、管理告警规则、重启服务及基准压测", "Dangerous", "POST /api/gpu/shrink, POST /api/system/restart|alerts/rules, POST/PUT/DELETE /api/settings*"),
                new("system:apikeys", "API Key 密钥全生命周期管理", "创建、查看、编辑、启停及吊销系统 API Key（高危管理员权限）", "Dangerous", "GET/POST/PUT/PATCH/DELETE /api/apikeys*")
            }
        )
    };

    private static readonly Dictionary<string, string> ToolToModuleMap = new(StringComparer.OrdinalIgnoreCase);

    static McpCatalogRegistry()
    {
        foreach (var category in Categories)
        {
            foreach (var tool in category.Tools)
            {
                ToolToModuleMap[tool.Name] = tool.ModuleCode;
            }
        }
    }

    /// <summary>
    /// 获取全量分类与工具元数据清单
    /// </summary>
    public static IReadOnlyList<McpCategoryCatalog> GetCatalog() => Categories;

    private static readonly Dictionary<string, McpToolCatalogItem> ToolItemMap =
        Categories.SelectMany(c => c.Tools).ToDictionary(t => Key(t.Name), StringComparer.Ordinal);

    /// <summary>归一化工具名（目录用 PascalCase，协议用 snake_case，比较前必须抹平）。</summary>
    private static string Key(string value) =>
        string.Concat(value.Where(char.IsLetterOrDigit)).ToLowerInvariant();

    /// <summary>
    /// 反查工具的提示词（用途 + 何时用 + 用邻居 + 上限）。
    /// 供 SDK 在构建 <c>tools/list</c> 时作为 description 的唯一事实源，
    /// 避免与 <c>[Description]</c> 特性维护两份互相漂移的文本。
    /// </summary>
    public static string? GetPrompt(string toolName)
    {
        if (string.IsNullOrWhiteSpace(toolName)) return null;
        return ToolItemMap.TryGetValue(Key(toolName), out var item) ? item.ComposePrompt() : null;
    }

    /// <summary>
    /// 跨工具硬约束：写入协议的 <c>initialize.instructions</c>。
    /// 只放「所有工具都要遵守」的规则，不复述单个工具的用途。
    /// </summary>
    public const string ServerInstructions =
        "这是一个知识库检索与文件阅读服务。请遵守以下顺序与约束：\n" +
        "1. 不确定有哪些数据源或知识库时，先调用 list_sources 或 knowledge_base_list 拿到合法名称/ID；不要凭空猜 sourceName 或 knowledgeBaseId。\n" +
        "2. 检索四选一：概念性问题用 semantic_search；精确词（错误码/函数名/配置项）用 lexical_search；两者都需要用 hybrid_search；已确定知识库范围用 knowledge_base_search。\n" +
        "2b. 若同一关键词既可指知识库切片也可指源码文件（如错误码、函数名），先判断来源：要读已索引的笔记/文档用 lexical_search，要在源码工程里按文件搜用 search_file_content。\n" +
        "3. 检索返回的每一条都带 chunkId + knowledgeBaseId。要读完整正文用 knowledge_base_drill_down；要确认片段来自哪个文件用 get_document_info（必须带 knowledgeBaseId）。\n" +
        "4. 所有文件路径必须来自 list_sources / get_file_tree 给出的根目录之下；绝对路径或越界路径会被沙箱拒绝（errorCode=path_denied）。\n" +
        "5. 每个工具的 topK / limit / maxMatches 都有上限（见各自描述）。需要更多结果时请收窄过滤条件（知识库、connectorId、pathKeyword），不要单纯加大数量。\n" +
        "6. 失败信封统一带 errorCode（not_found / invalid_argument / too_large / path_denied / forbidden 等），请按码决定重试还是放弃，不要只读文本。";

    /// <summary>
    /// 根据 MCP 工具名称反查其所属的业务功能模块代号（如 "semantic_search" -> "search", "get_file_tree" -> "files"）
    /// </summary>
    public static string? GetModuleByToolName(string toolName)
    {
        if (string.IsNullOrWhiteSpace(toolName)) return null;
        if (ToolToModuleMap.TryGetValue(toolName, out var module)) return module;
        return ToolItemMap.TryGetValue(Key(toolName), out var item) ? item.ModuleCode : null;
    }

    /// <summary>
    /// 反查工具的风险等级（"Read" / "Execute" / "Dangerous"），供协议 annotations 使用。
    /// </summary>
    public static string? GetRiskLevel(string toolName)
    {
        if (string.IsNullOrWhiteSpace(toolName)) return null;

        // 目录用 PascalCase（get_file_tree），协议工具名是 snake_case（get_file_tree）：
        // 归一化后比较，避免两套命名互相查不到。
        static string Key(string value) =>
            string.Concat(value.Where(char.IsLetterOrDigit)).ToLowerInvariant();

        var target = Key(toolName);
        foreach (var category in Categories)
        {
            foreach (var tool in category.Tools)
            {
                if (Key(tool.Name) == target) return tool.RiskLevel;
            }
        }
        return null;
    }

    /// <summary>
    /// 根据 MCP 工具名称反查其所需权限作用域（优先返回显式 RequiredScope，否则回退为 "{ModuleCode}:read"）
    /// </summary>
    public static string? GetRequiredScopeByToolName(string toolName)
    {
        if (string.IsNullOrWhiteSpace(toolName)) return null;
        if (ToolItemMap.TryGetValue(Key(toolName), out var item))
        {
            return !string.IsNullOrWhiteSpace(item.RequiredScope)
                ? item.RequiredScope
                : $"{item.ModuleCode}:read";
        }
        var module = GetModuleByToolName(toolName);
        return string.IsNullOrWhiteSpace(module) ? null : $"{module}:read";
    }

    /// <summary>
    /// 获取目录内注册的全部合法粗粒度模块代号与细粒度 REST Scope 集合
    /// </summary>
    public static IReadOnlySet<string> GetAllRegisteredScopes()
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var cat in Categories)
        {
            set.Add(cat.ModuleCode);
            if (cat.RestActions != null)
            {
                foreach (var action in cat.RestActions)
                {
                    set.Add(action.Scope);
                }
            }
            foreach (var tool in cat.Tools)
            {
                if (!string.IsNullOrWhiteSpace(tool.RequiredScope))
                {
                    set.Add(tool.RequiredScope);
                }
            }
        }
        return set;
    }

    /// <summary>
    /// 检查给定 Scope 是否在统一目录中合法注册（含模块级或动作级）
    /// </summary>
    public static bool IsRegisteredScope(string? scope)
    {
        if (string.IsNullOrWhiteSpace(scope)) return false;
        return GetAllRegisteredScopes().Contains(scope.Trim());
    }

    /// <summary>
    /// 计算目录结构签名（SHA-256 前 16 位），供前后端检测服务目录版本漂移
    /// </summary>
    public static string ComputeCatalogDigest()
    {
        var parts = Categories
            .OrderBy(c => c.ModuleCode, StringComparer.Ordinal)
            .Select(c =>
            {
                var actions = string.Join(",", (c.RestActions ?? Enumerable.Empty<RestActionCatalogItem>()).Select(a => a.Scope).OrderBy(s => s, StringComparer.Ordinal));
                var tools = string.Join(",", c.Tools.Select(t => t.Name).OrderBy(s => s, StringComparer.Ordinal));
                return $"{c.ModuleCode}|[{actions}]|[{tools}]";
            });
        var raw = string.Join(";", parts);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(raw));
        return Convert.ToHexString(hash)[..16].ToLowerInvariant();
    }

    /// <summary>
    /// 检查指定工具名称是否为系统内已知工具
    /// </summary>
    public static bool IsKnownTool(string toolName)
    {
        if (string.IsNullOrWhiteSpace(toolName)) return false;
        return ToolToModuleMap.ContainsKey(toolName) || ToolItemMap.ContainsKey(Key(toolName));
    }
}
