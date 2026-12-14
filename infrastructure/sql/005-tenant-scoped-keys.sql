-- 005: tenant-scoped foreign keys (defence in depth for tenant isolation).
-- Every child row must reference a parent row of the same tenant. Each parent gets a unique key on
-- (TenantId, Id), and each single-column foreign key to a tenant-owned parent is replaced by one on
-- (TenantId, <parent id>). Idempotent; no GO separators. Adding a constraint WITH CHECK fails if existing
-- rows already reference another tenant's parent, which would be a data bug to fix before deploying.

IF NOT EXISTS (SELECT 1 FROM sys.key_constraints WHERE name = 'UX_Users_Tenant_Id' AND parent_object_id = OBJECT_ID('tenancy.Users'))
    ALTER TABLE tenancy.Users ADD CONSTRAINT UX_Users_Tenant_Id UNIQUE (TenantId, Id);

IF NOT EXISTS (SELECT 1 FROM sys.key_constraints WHERE name = 'UX_Services_Tenant_Id' AND parent_object_id = OBJECT_ID('incidents.Services'))
    ALTER TABLE incidents.Services ADD CONSTRAINT UX_Services_Tenant_Id UNIQUE (TenantId, Id);

IF NOT EXISTS (SELECT 1 FROM sys.key_constraints WHERE name = 'UX_Incidents_Tenant_Id' AND parent_object_id = OBJECT_ID('incidents.Incidents'))
    ALTER TABLE incidents.Incidents ADD CONSTRAINT UX_Incidents_Tenant_Id UNIQUE (TenantId, Id);

IF NOT EXISTS (SELECT 1 FROM sys.key_constraints WHERE name = 'UX_KnowledgeDocuments_Tenant_Id' AND parent_object_id = OBJECT_ID('knowledge.KnowledgeDocuments'))
    ALTER TABLE knowledge.KnowledgeDocuments ADD CONSTRAINT UX_KnowledgeDocuments_Tenant_Id UNIQUE (TenantId, Id);

IF NOT EXISTS (SELECT 1 FROM sys.key_constraints WHERE name = 'UX_InvestigationTasks_Tenant_Id' AND parent_object_id = OBJECT_ID('investigations.InvestigationTasks'))
    ALTER TABLE investigations.InvestigationTasks ADD CONSTRAINT UX_InvestigationTasks_Tenant_Id UNIQUE (TenantId, Id);

IF NOT EXISTS (SELECT 1 FROM sys.key_constraints WHERE name = 'UX_RemediationPlans_Tenant_Id' AND parent_object_id = OBJECT_ID('remediation.RemediationPlans'))
    ALTER TABLE remediation.RemediationPlans ADD CONSTRAINT UX_RemediationPlans_Tenant_Id UNIQUE (TenantId, Id);

IF NOT EXISTS (SELECT 1 FROM sys.key_constraints WHERE name = 'UX_Approvals_Tenant_Id' AND parent_object_id = OBJECT_ID('remediation.Approvals'))
    ALTER TABLE remediation.Approvals ADD CONSTRAINT UX_Approvals_Tenant_Id UNIQUE (TenantId, Id);

IF NOT EXISTS (SELECT 1 FROM sys.key_constraints WHERE name = 'UX_AgentActions_Tenant_Id' AND parent_object_id = OBJECT_ID('remediation.AgentActions'))
    ALTER TABLE remediation.AgentActions ADD CONSTRAINT UX_AgentActions_Tenant_Id UNIQUE (TenantId, Id);

IF OBJECT_ID('incidents.FK_Incidents_Services', 'F') IS NOT NULL
    ALTER TABLE incidents.Incidents DROP CONSTRAINT FK_Incidents_Services;
IF OBJECT_ID('incidents.FK_Incidents_Services_Tenant', 'F') IS NULL
    ALTER TABLE incidents.Incidents WITH CHECK ADD CONSTRAINT FK_Incidents_Services_Tenant
        FOREIGN KEY (TenantId, ServiceId) REFERENCES incidents.Services(TenantId, Id);

IF OBJECT_ID('incidents.FK_Incidents_Assignees', 'F') IS NOT NULL
    ALTER TABLE incidents.Incidents DROP CONSTRAINT FK_Incidents_Assignees;
IF OBJECT_ID('incidents.FK_Incidents_Assignees_Tenant', 'F') IS NULL
    ALTER TABLE incidents.Incidents WITH CHECK ADD CONSTRAINT FK_Incidents_Assignees_Tenant
        FOREIGN KEY (TenantId, AssigneeId) REFERENCES tenancy.Users(TenantId, Id);

IF OBJECT_ID('incidents.FK_IncidentEvents_Incidents', 'F') IS NOT NULL
    ALTER TABLE incidents.IncidentEvents DROP CONSTRAINT FK_IncidentEvents_Incidents;
IF OBJECT_ID('incidents.FK_IncidentEvents_Incidents_Tenant', 'F') IS NULL
    ALTER TABLE incidents.IncidentEvents WITH CHECK ADD CONSTRAINT FK_IncidentEvents_Incidents_Tenant
        FOREIGN KEY (TenantId, IncidentId) REFERENCES incidents.Incidents(TenantId, Id);

IF OBJECT_ID('knowledge.FK_KnowledgeChunks_KnowledgeDocuments', 'F') IS NOT NULL
    ALTER TABLE knowledge.KnowledgeChunks DROP CONSTRAINT FK_KnowledgeChunks_KnowledgeDocuments;
IF OBJECT_ID('knowledge.FK_KnowledgeChunks_KnowledgeDocuments_Tenant', 'F') IS NULL
    ALTER TABLE knowledge.KnowledgeChunks WITH CHECK ADD CONSTRAINT FK_KnowledgeChunks_KnowledgeDocuments_Tenant
        FOREIGN KEY (TenantId, DocumentId) REFERENCES knowledge.KnowledgeDocuments(TenantId, Id) ON DELETE CASCADE;

IF OBJECT_ID('investigations.FK_InvestigationTasks_Incidents', 'F') IS NOT NULL
    ALTER TABLE investigations.InvestigationTasks DROP CONSTRAINT FK_InvestigationTasks_Incidents;
IF OBJECT_ID('investigations.FK_InvestigationTasks_Incidents_Tenant', 'F') IS NULL
    ALTER TABLE investigations.InvestigationTasks WITH CHECK ADD CONSTRAINT FK_InvestigationTasks_Incidents_Tenant
        FOREIGN KEY (TenantId, IncidentId) REFERENCES incidents.Incidents(TenantId, Id);

IF OBJECT_ID('investigations.FK_InvestigationEvents_Tasks', 'F') IS NOT NULL
    ALTER TABLE investigations.InvestigationEvents DROP CONSTRAINT FK_InvestigationEvents_Tasks;
IF OBJECT_ID('investigations.FK_InvestigationEvents_Tasks_Tenant', 'F') IS NULL
    ALTER TABLE investigations.InvestigationEvents WITH CHECK ADD CONSTRAINT FK_InvestigationEvents_Tasks_Tenant
        FOREIGN KEY (TenantId, TaskId) REFERENCES investigations.InvestigationTasks(TenantId, Id);

IF OBJECT_ID('investigations.FK_IncidentEvidence_Incidents', 'F') IS NOT NULL
    ALTER TABLE investigations.IncidentEvidence DROP CONSTRAINT FK_IncidentEvidence_Incidents;
IF OBJECT_ID('investigations.FK_IncidentEvidence_Incidents_Tenant', 'F') IS NULL
    ALTER TABLE investigations.IncidentEvidence WITH CHECK ADD CONSTRAINT FK_IncidentEvidence_Incidents_Tenant
        FOREIGN KEY (TenantId, IncidentId) REFERENCES incidents.Incidents(TenantId, Id);

IF OBJECT_ID('investigations.FK_IncidentEvidence_Tasks', 'F') IS NOT NULL
    ALTER TABLE investigations.IncidentEvidence DROP CONSTRAINT FK_IncidentEvidence_Tasks;
IF OBJECT_ID('investigations.FK_IncidentEvidence_Tasks_Tenant', 'F') IS NULL
    ALTER TABLE investigations.IncidentEvidence WITH CHECK ADD CONSTRAINT FK_IncidentEvidence_Tasks_Tenant
        FOREIGN KEY (TenantId, TaskId) REFERENCES investigations.InvestigationTasks(TenantId, Id);

IF OBJECT_ID('investigations.FK_RootCauseHypotheses_Incidents', 'F') IS NOT NULL
    ALTER TABLE investigations.RootCauseHypotheses DROP CONSTRAINT FK_RootCauseHypotheses_Incidents;
IF OBJECT_ID('investigations.FK_RootCauseHypotheses_Incidents_Tenant', 'F') IS NULL
    ALTER TABLE investigations.RootCauseHypotheses WITH CHECK ADD CONSTRAINT FK_RootCauseHypotheses_Incidents_Tenant
        FOREIGN KEY (TenantId, IncidentId) REFERENCES incidents.Incidents(TenantId, Id);

IF OBJECT_ID('investigations.FK_RootCauseHypotheses_Tasks', 'F') IS NOT NULL
    ALTER TABLE investigations.RootCauseHypotheses DROP CONSTRAINT FK_RootCauseHypotheses_Tasks;
IF OBJECT_ID('investigations.FK_RootCauseHypotheses_Tasks_Tenant', 'F') IS NULL
    ALTER TABLE investigations.RootCauseHypotheses WITH CHECK ADD CONSTRAINT FK_RootCauseHypotheses_Tasks_Tenant
        FOREIGN KEY (TenantId, TaskId) REFERENCES investigations.InvestigationTasks(TenantId, Id);

IF OBJECT_ID('remediation.FK_RemediationPlans_Incidents', 'F') IS NOT NULL
    ALTER TABLE remediation.RemediationPlans DROP CONSTRAINT FK_RemediationPlans_Incidents;
IF OBJECT_ID('remediation.FK_RemediationPlans_Incidents_Tenant', 'F') IS NULL
    ALTER TABLE remediation.RemediationPlans WITH CHECK ADD CONSTRAINT FK_RemediationPlans_Incidents_Tenant
        FOREIGN KEY (TenantId, IncidentId) REFERENCES incidents.Incidents(TenantId, Id);

IF OBJECT_ID('remediation.FK_RemediationPlans_Tasks', 'F') IS NOT NULL
    ALTER TABLE remediation.RemediationPlans DROP CONSTRAINT FK_RemediationPlans_Tasks;
IF OBJECT_ID('remediation.FK_RemediationPlans_Tasks_Tenant', 'F') IS NULL
    ALTER TABLE remediation.RemediationPlans WITH CHECK ADD CONSTRAINT FK_RemediationPlans_Tasks_Tenant
        FOREIGN KEY (TenantId, SourceTaskId) REFERENCES investigations.InvestigationTasks(TenantId, Id);

IF OBJECT_ID('remediation.FK_Approvals_Incidents', 'F') IS NOT NULL
    ALTER TABLE remediation.Approvals DROP CONSTRAINT FK_Approvals_Incidents;
IF OBJECT_ID('remediation.FK_Approvals_Incidents_Tenant', 'F') IS NULL
    ALTER TABLE remediation.Approvals WITH CHECK ADD CONSTRAINT FK_Approvals_Incidents_Tenant
        FOREIGN KEY (TenantId, IncidentId) REFERENCES incidents.Incidents(TenantId, Id);

IF OBJECT_ID('remediation.FK_Approvals_Plans', 'F') IS NOT NULL
    ALTER TABLE remediation.Approvals DROP CONSTRAINT FK_Approvals_Plans;
IF OBJECT_ID('remediation.FK_Approvals_Plans_Tenant', 'F') IS NULL
    ALTER TABLE remediation.Approvals WITH CHECK ADD CONSTRAINT FK_Approvals_Plans_Tenant
        FOREIGN KEY (TenantId, PlanId) REFERENCES remediation.RemediationPlans(TenantId, Id);

IF OBJECT_ID('remediation.FK_AgentActions_Incidents', 'F') IS NOT NULL
    ALTER TABLE remediation.AgentActions DROP CONSTRAINT FK_AgentActions_Incidents;
IF OBJECT_ID('remediation.FK_AgentActions_Incidents_Tenant', 'F') IS NULL
    ALTER TABLE remediation.AgentActions WITH CHECK ADD CONSTRAINT FK_AgentActions_Incidents_Tenant
        FOREIGN KEY (TenantId, IncidentId) REFERENCES incidents.Incidents(TenantId, Id);

IF OBJECT_ID('remediation.FK_AgentActions_Plans', 'F') IS NOT NULL
    ALTER TABLE remediation.AgentActions DROP CONSTRAINT FK_AgentActions_Plans;
IF OBJECT_ID('remediation.FK_AgentActions_Plans_Tenant', 'F') IS NULL
    ALTER TABLE remediation.AgentActions WITH CHECK ADD CONSTRAINT FK_AgentActions_Plans_Tenant
        FOREIGN KEY (TenantId, PlanId) REFERENCES remediation.RemediationPlans(TenantId, Id);

IF OBJECT_ID('remediation.FK_AgentActions_Approvals', 'F') IS NOT NULL
    ALTER TABLE remediation.AgentActions DROP CONSTRAINT FK_AgentActions_Approvals;
IF OBJECT_ID('remediation.FK_AgentActions_Approvals_Tenant', 'F') IS NULL
    ALTER TABLE remediation.AgentActions WITH CHECK ADD CONSTRAINT FK_AgentActions_Approvals_Tenant
        FOREIGN KEY (TenantId, ApprovalId) REFERENCES remediation.Approvals(TenantId, Id);

IF OBJECT_ID('remediation.FK_RecoveryVerifications_Incidents', 'F') IS NOT NULL
    ALTER TABLE remediation.RecoveryVerifications DROP CONSTRAINT FK_RecoveryVerifications_Incidents;
IF OBJECT_ID('remediation.FK_RecoveryVerifications_Incidents_Tenant', 'F') IS NULL
    ALTER TABLE remediation.RecoveryVerifications WITH CHECK ADD CONSTRAINT FK_RecoveryVerifications_Incidents_Tenant
        FOREIGN KEY (TenantId, IncidentId) REFERENCES incidents.Incidents(TenantId, Id);

IF OBJECT_ID('remediation.FK_RecoveryVerifications_Actions', 'F') IS NOT NULL
    ALTER TABLE remediation.RecoveryVerifications DROP CONSTRAINT FK_RecoveryVerifications_Actions;
IF OBJECT_ID('remediation.FK_RecoveryVerifications_Actions_Tenant', 'F') IS NULL
    ALTER TABLE remediation.RecoveryVerifications WITH CHECK ADD CONSTRAINT FK_RecoveryVerifications_Actions_Tenant
        FOREIGN KEY (TenantId, ActionId) REFERENCES remediation.AgentActions(TenantId, Id);

IF OBJECT_ID('remediation.FK_IncidentReports_Incidents', 'F') IS NOT NULL
    ALTER TABLE remediation.IncidentReports DROP CONSTRAINT FK_IncidentReports_Incidents;
IF OBJECT_ID('remediation.FK_IncidentReports_Incidents_Tenant', 'F') IS NULL
    ALTER TABLE remediation.IncidentReports WITH CHECK ADD CONSTRAINT FK_IncidentReports_Incidents_Tenant
        FOREIGN KEY (TenantId, IncidentId) REFERENCES incidents.Incidents(TenantId, Id);
