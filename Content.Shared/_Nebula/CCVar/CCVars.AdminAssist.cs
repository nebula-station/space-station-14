// SPDX-FileCopyrightText: 2026 yellow-apple34
//
// SPDX-License-Identifier: AGPL-3.0-or-later

using Robust.Shared.Configuration;

namespace Content.Shared._Nebula.CCVar;

public sealed partial class NCCVars
{
    public static readonly CVarDef<bool> AHelpPersist =
        CVarDef.Create("admin_assist.ahelp_persist", false, CVar.SERVERONLY);

    /// <summary>
    /// Пустое значение отключает эндпоинт. Не должен совпадать с admin.api_token.
    /// </summary>
    public static readonly CVarDef<string> AdminAssistRoundStateToken =
        CVarDef.Create("admin_assist.round_state_token", string.Empty, CVar.SERVERONLY | CVar.CONFIDENTIAL);

    /// <summary>
    /// Запросов с одного адреса за 10 секунд.
    /// </summary>
    public static readonly CVarDef<int> AdminAssistRoundStateRateLimit =
        CVarDef.Create("admin_assist.round_state_rate_limit", 30, CVar.SERVERONLY);

    /// <summary>
    /// Только Postgres; роли игры нужен SELECT из ops/admin_assist.sql сайдкара.
    /// </summary>
    public static readonly CVarDef<bool> AdminAssistInGameBriefings =
        CVarDef.Create("admin_assist.ingame_briefings", false, CVar.SERVER | CVar.REPLICATED);

    /// <summary>
    /// Новые значения admin_assist.* доходят до сайдкара только после его перезапуска.
    /// </summary>
    public static readonly CVarDef<bool> AdminAssistSidecar =
        CVarDef.Create("admin_assist.sidecar", false, CVar.SERVERONLY);

    /// <summary>
    /// Python 3.12–3.14.
    /// </summary>
    public static readonly CVarDef<string> AdminAssistSidecarPython =
        CVarDef.Create("admin_assist.sidecar_python", "python3", CVar.SERVERONLY);

    /// <summary>
    /// Пустое значение: admin_assist рядом с сервером.
    /// </summary>
    public static readonly CVarDef<string> AdminAssistSidecarDir =
        CVarDef.Create("admin_assist.sidecar_dir", string.Empty, CVar.SERVERONLY);

    public static readonly CVarDef<string> AdminAssistGameDsn =
        CVarDef.Create("admin_assist.game_dsn", string.Empty, CVar.SERVERONLY | CVar.CONFIDENTIAL);

    public static readonly CVarDef<string> AdminAssistOwnDsn =
        CVarDef.Create("admin_assist.own_dsn", string.Empty, CVar.SERVERONLY | CVar.CONFIDENTIAL);

    public static readonly CVarDef<int> AdminAssistDbStatementTimeoutMs =
        CVarDef.Create("admin_assist.db_statement_timeout_ms", 5000, CVar.SERVERONLY);

    public static readonly CVarDef<string> AdminAssistKidMeshBaseUrl =
        CVarDef.Create("admin_assist.kidmesh_base_url", "https://api.kidmesh.best/v1", CVar.SERVERONLY);

    public static readonly CVarDef<float> AdminAssistKidMeshTimeoutS =
        CVarDef.Create("admin_assist.kidmesh_timeout_s", 60f, CVar.SERVERONLY);

    public static readonly CVarDef<int> AdminAssistKidMeshMaxRetries =
        CVarDef.Create("admin_assist.kidmesh_max_retries", 2, CVar.SERVERONLY);

    /// <summary>
    /// Пауза тира после HTTP 401/402/403.
    /// </summary>
    public static readonly CVarDef<float> AdminAssistKidMeshPauseS =
        CVarDef.Create("admin_assist.kidmesh_pause_s", 600f, CVar.SERVERONLY);

    /// <summary>
    /// KIDMesh подменяет system-сообщение на некоторых моделях. Оставьте включённым.
    /// </summary>
    public static readonly CVarDef<bool> AdminAssistKidMeshFoldSystem =
        CVarDef.Create("admin_assist.kidmesh_fold_system", true, CVar.SERVERONLY);

    /// <summary>
    /// Пустое значение отключает проверку.
    /// </summary>
    public static readonly CVarDef<string> AdminAssistKidMeshCatalogUrl =
        CVarDef.Create("admin_assist.kidmesh_catalog_url", "https://kidmesh.best/api/models", CVar.SERVERONLY);

    public static readonly CVarDef<float> AdminAssistCatalogPollS =
        CVarDef.Create("admin_assist.catalog_poll_s", 600f, CVar.SERVERONLY);

    public static readonly CVarDef<string> AdminAssistKidMeshKey =
        CVarDef.Create("admin_assist.kidmesh_key", string.Empty, CVar.SERVERONLY | CVar.CONFIDENTIAL);

    public static readonly CVarDef<string> AdminAssistModelMainId =
        CVarDef.Create("admin_assist.model_main_id", "gpt-6.2-sol", CVar.SERVERONLY);

    /// <summary>
    /// Пустой берётся из admin_assist.kidmesh_key.
    /// </summary>
    public static readonly CVarDef<string> AdminAssistModelMainKey =
        CVarDef.Create("admin_assist.model_main_key", string.Empty, CVar.SERVERONLY | CVar.CONFIDENTIAL);

    public static readonly CVarDef<float> AdminAssistModelMainMultiplier =
        CVarDef.Create("admin_assist.model_main_multiplier", 4.0f, CVar.SERVERONLY);

    public static readonly CVarDef<string> AdminAssistModelFallbackId =
        CVarDef.Create("admin_assist.model_fallback_id", "deepseek-v4.1-flash-1017", CVar.SERVERONLY);

    public static readonly CVarDef<string> AdminAssistModelFallbackKey =
        CVarDef.Create("admin_assist.model_fallback_key", string.Empty, CVar.SERVERONLY | CVar.CONFIDENTIAL);

    public static readonly CVarDef<float> AdminAssistModelFallbackMultiplier =
        CVarDef.Create("admin_assist.model_fallback_multiplier", 0.65f, CVar.SERVERONLY);

    public static readonly CVarDef<string> AdminAssistModelSmallId =
        CVarDef.Create("admin_assist.model_small_id", "gemini-3.5-flash-lite", CVar.SERVERONLY);

    public static readonly CVarDef<string> AdminAssistModelSmallKey =
        CVarDef.Create("admin_assist.model_small_key", string.Empty, CVar.SERVERONLY | CVar.CONFIDENTIAL);

    public static readonly CVarDef<float> AdminAssistModelSmallMultiplier =
        CVarDef.Create("admin_assist.model_small_multiplier", 0.6f, CVar.SERVERONLY);

    public static readonly CVarDef<string> AdminAssistModelFastId =
        CVarDef.Create("admin_assist.model_fast_id", "gpt-6.1-terra", CVar.SERVERONLY);

    public static readonly CVarDef<string> AdminAssistModelFastKey =
        CVarDef.Create("admin_assist.model_fast_key", string.Empty, CVar.SERVERONLY | CVar.CONFIDENTIAL);

    public static readonly CVarDef<float> AdminAssistModelFastMultiplier =
        CVarDef.Create("admin_assist.model_fast_multiplier", 3.6f, CVar.SERVERONLY);

    public static readonly CVarDef<string> AdminAssistModelTinyId =
        CVarDef.Create("admin_assist.model_tiny_id", "deepseek-v4-flash", CVar.SERVERONLY);

    public static readonly CVarDef<string> AdminAssistModelTinyKey =
        CVarDef.Create("admin_assist.model_tiny_key", string.Empty, CVar.SERVERONLY | CVar.CONFIDENTIAL);

    public static readonly CVarDef<float> AdminAssistModelTinyMultiplier =
        CVarDef.Create("admin_assist.model_tiny_multiplier", 0.1f, CVar.SERVERONLY);

    public static readonly CVarDef<string> AdminAssistFeatureTips =
        CVarDef.Create("admin_assist.feature_tips", "tiny:none", CVar.SERVERONLY);

    public static readonly CVarDef<bool> AdminAssistTips =
        CVarDef.Create("admin_assist.tips", true, CVar.SERVERONLY);

    public static readonly CVarDef<bool> AdminAssistTipsShown =
        CVarDef.Create("admin_assist.tips_shown", true, CVar.CLIENTONLY | CVar.ARCHIVE);

    public static readonly CVarDef<string> AdminAssistTipsSeen =
        CVarDef.Create("admin_assist.tips_seen", string.Empty, CVar.CLIENTONLY | CVar.ARCHIVE);

    /// <summary>
    /// "&lt;тир&gt;:&lt;уровень рассуждений&gt;", тир: main|fast|fallback|small|tiny, уровень: none|low|medium|high.
    /// </summary>
    public static readonly CVarDef<string> AdminAssistFeatureAHelpRouter =
        CVarDef.Create("admin_assist.feature_ahelp_router", "fast:none", CVar.SERVERONLY);

    public static readonly CVarDef<string> AdminAssistFeatureAHelpAnswer =
        CVarDef.Create("admin_assist.feature_ahelp_answer", "main:low", CVar.SERVERONLY);

    public static readonly CVarDef<string> AdminAssistFeatureAHelpAgent =
        CVarDef.Create("admin_assist.feature_ahelp_agent", "main:low", CVar.SERVERONLY);

    public static readonly CVarDef<string> AdminAssistFeatureAHelpBug =
        CVarDef.Create("admin_assist.feature_ahelp_bug", "main:low", CVar.SERVERONLY);

    public static readonly CVarDef<string> AdminAssistFeatureAHelpRequest =
        CVarDef.Create("admin_assist.feature_ahelp_request", "small:none", CVar.SERVERONLY);

    public static readonly CVarDef<string> AdminAssistFeatureAHelpComplaint =
        CVarDef.Create("admin_assist.feature_ahelp_complaint", "main:low", CVar.SERVERONLY);

    public static readonly CVarDef<string> AdminAssistFeatureClaimCheck =
        CVarDef.Create("admin_assist.feature_claim_check", "fast:none", CVar.SERVERONLY);

    public static readonly CVarDef<string> AdminAssistFeatureProofread =
        CVarDef.Create("admin_assist.feature_proofread", "small:none", CVar.SERVERONLY);

    public static readonly CVarDef<string> AdminAssistFeatureDoneTyping =
        CVarDef.Create("admin_assist.feature_done_typing", "small:none", CVar.SERVERONLY);

    public static readonly CVarDef<float> AdminAssistPriceRubPerMTok =
        CVarDef.Create("admin_assist.price_rub_per_mtok", 4.35f, CVar.SERVERONLY);

    public static readonly CVarDef<float> AdminAssistCachedInputFactor =
        CVarDef.Create("admin_assist.cached_input_factor", 0.5f, CVar.SERVERONLY);

    public static readonly CVarDef<float> AdminAssistBudgetRub =
        CVarDef.Create("admin_assist.budget_rub", 750f, CVar.SERVERONLY);

    public static readonly CVarDef<float> AdminAssistBudgetAlertFraction =
        CVarDef.Create("admin_assist.budget_alert_fraction", 0.8f, CVar.SERVERONLY);

    /// <summary>
    /// Пустое значение у сайдкара, запущенного сервером, подставляется по status.bind.
    /// </summary>
    public static readonly CVarDef<string> AdminAssistRoundStateUrl =
        CVarDef.Create("admin_assist.round_state_url", string.Empty, CVar.SERVERONLY);

    public static readonly CVarDef<float> AdminAssistRoundStateTimeoutS =
        CVarDef.Create("admin_assist.round_state_timeout_s", 3f, CVar.SERVERONLY);

    public static readonly CVarDef<int> AdminAssistContextBeforeS =
        CVarDef.Create("admin_assist.context_before_s", 300, CVar.SERVERONLY);

    public static readonly CVarDef<int> AdminAssistContextAfterS =
        CVarDef.Create("admin_assist.context_after_s", 10, CVar.SERVERONLY);

    public static readonly CVarDef<int> AdminAssistContextMaxLogLines =
        CVarDef.Create("admin_assist.context_max_log_lines", 150, CVar.SERVERONLY);

    public static readonly CVarDef<int> AdminAssistContextMaxParticipants =
        CVarDef.Create("admin_assist.context_max_participants", 6, CVar.SERVERONLY);

    /// <summary>
    /// Одно правило на строку с номером; путь от папки сайдкара.
    /// </summary>
    public static readonly CVarDef<string> AdminAssistRulesFile =
        CVarDef.Create("admin_assist.rules_file", "rules/nebula.ru.txt", CVar.SERVERONLY);

    public static readonly CVarDef<float> AdminAssistPollS =
        CVarDef.Create("admin_assist.poll_s", 2f, CVar.SERVERONLY);

    public static readonly CVarDef<float> AdminAssistDetectorDebounceS =
        CVarDef.Create("admin_assist.detector_debounce_s", 6f, CVar.SERVERONLY);

    public static readonly CVarDef<float> AdminAssistDetectorForceS =
        CVarDef.Create("admin_assist.detector_force_s", 75f, CVar.SERVERONLY);

    public static readonly CVarDef<float> AdminAssistTicketGapS =
        CVarDef.Create("admin_assist.ticket_gap_s", 900f, CVar.SERVERONLY);

    public static readonly CVarDef<float> AdminAssistTicketStaleS =
        CVarDef.Create("admin_assist.ticket_stale_s", 600f, CVar.SERVERONLY);

    public static readonly CVarDef<int> AdminAssistTicketMaxSummaries =
        CVarDef.Create("admin_assist.ticket_max_summaries", 3, CVar.SERVERONLY);

    public static readonly CVarDef<string> AdminAssistAutoMode =
        CVarDef.Create("admin_assist.auto_mode", "off", CVar.SERVERONLY);

    public static readonly CVarDef<bool> AdminAssistTicketsUi =
        CVarDef.Create("admin_assist.tickets_ui", false, CVar.SERVER | CVar.REPLICATED);

    public static readonly CVarDef<bool> AdminAssistAgent =
        CVarDef.Create("admin_assist.agent", true, CVar.SERVERONLY);

    public static readonly CVarDef<bool> AdminAssistAgentComplaint =
        CVarDef.Create("admin_assist.agent_complaint", true, CVar.SERVERONLY);

    public static readonly CVarDef<bool> AdminAssistProposals =
        CVarDef.Create("admin_assist.proposals", true, CVar.SERVERONLY);

    public static readonly CVarDef<float> AdminAssistProposalsQuietS =
        CVarDef.Create("admin_assist.proposals_quiet_s", 120f, CVar.SERVERONLY);

    public static readonly CVarDef<float> AdminAssistProposalsPollS =
        CVarDef.Create("admin_assist.proposals_poll_s", 15f, CVar.SERVERONLY);

    public static readonly CVarDef<string> AdminAssistProposalCards =
        CVarDef.Create("admin_assist.proposal_cards", "cards", CVar.CLIENTONLY | CVar.ARCHIVE);

    public static readonly CVarDef<string> AdminAssistQuickRepliesFile =
        CVarDef.Create("admin_assist.quick_replies_file", "knowledge/quick_replies.ru.txt", CVar.SERVERONLY);

    public static readonly CVarDef<string> AdminAssistSourceUrl =
        CVarDef.Create("admin_assist.source_url", string.Empty, CVar.SERVERONLY);

    public static readonly CVarDef<float> AdminAssistLiveCacheS =
        CVarDef.Create("admin_assist.live_cache_s", 60f, CVar.SERVERONLY);

    public static readonly CVarDef<string> AdminAssistFeatureAHelpAsk =
        CVarDef.Create("admin_assist.feature_ahelp_ask", "main:low", CVar.SERVERONLY);

    public static readonly CVarDef<string> AdminAssistFeatureLogDigest =
        CVarDef.Create("admin_assist.feature_log_digest", "main:none", CVar.SERVERONLY);

    public static readonly CVarDef<string> AdminAssistFeatureProposals =
        CVarDef.Create("admin_assist.feature_proposals", "small:none", CVar.SERVERONLY);

    public static readonly CVarDef<string> AdminAssistAgentProtocol =
        CVarDef.Create("admin_assist.agent_protocol", "text", CVar.SERVERONLY);

    public static readonly CVarDef<int> AdminAssistAgentCallsQuestion =
        CVarDef.Create("admin_assist.agent_calls_question", 8, CVar.SERVERONLY);

    public static readonly CVarDef<int> AdminAssistAgentCallsComplaint =
        CVarDef.Create("admin_assist.agent_calls_complaint", 14, CVar.SERVERONLY);

    public static readonly CVarDef<float> AdminAssistAgentTimeS =
        CVarDef.Create("admin_assist.agent_time_s", 120f, CVar.SERVERONLY);

    public static readonly CVarDef<float> AdminAssistAgentBackgroundTimeS =
        CVarDef.Create("admin_assist.agent_background_time_s", 180f, CVar.SERVERONLY);

    public static readonly CVarDef<int> AdminAssistAgentRunTokens =
        CVarDef.Create("admin_assist.agent_run_tokens", 150000, CVar.SERVERONLY);

    public static readonly CVarDef<float> AdminAssistFastPathScore =
        CVarDef.Create("admin_assist.fast_path_score", 0.6f, CVar.SERVERONLY);

    public static readonly CVarDef<float> AdminAssistTypingSettleS =
        CVarDef.Create("admin_assist.typing_settle_s", 5f, CVar.SERVERONLY);

    public static readonly CVarDef<float> AdminAssistTypingWaitS =
        CVarDef.Create("admin_assist.typing_wait_s", 15f, CVar.SERVERONLY);

    public static readonly CVarDef<float> AdminAssistFollowupS =
        CVarDef.Create("admin_assist.followup_s", 60f, CVar.SERVERONLY);

    public static readonly CVarDef<string> AdminAssistResourcesDir =
        CVarDef.Create("admin_assist.resources_dir", string.Empty, CVar.SERVERONLY);

    public static readonly CVarDef<string> AdminAssistSourceDir =
        CVarDef.Create("admin_assist.source_dir", string.Empty, CVar.SERVERONLY);

    public static readonly CVarDef<int> AdminAssistHttpPort =
        CVarDef.Create("admin_assist.http_port", 0, CVar.SERVERONLY);

    public static readonly CVarDef<string> AdminAssistHttpToken =
        CVarDef.Create("admin_assist.http_token", string.Empty, CVar.SERVERONLY | CVar.CONFIDENTIAL);

    public static readonly CVarDef<int> AdminAssistMcpPort =
        CVarDef.Create("admin_assist.mcp_port", 0, CVar.SERVERONLY);

    public static readonly CVarDef<bool> AdminAssistProofreadSend =
        CVarDef.Create("admin_assist.proofread_send", false, CVar.CLIENTONLY | CVar.ARCHIVE);

    public static readonly CVarDef<int> AdminAssistSummaryMaxTokens =
        CVarDef.Create("admin_assist.summary_max_tokens", 4000, CVar.SERVERONLY);

    public static readonly CVarDef<int> AdminAssistMaxParallelCalls =
        CVarDef.Create("admin_assist.max_parallel_calls", 3, CVar.SERVERONLY);

    public static readonly CVarDef<float> AdminAssistFeedbackPollS =
        CVarDef.Create("admin_assist.feedback_poll_s", 300f, CVar.SERVERONLY);

    public static readonly CVarDef<bool> AdminAssistErpTextToModel =
        CVarDef.Create("admin_assist.erp_text_to_model", false, CVar.SERVERONLY);
}
