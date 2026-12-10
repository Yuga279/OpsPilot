export type Role = 'Viewer' | 'Engineer' | 'Approver' | 'Admin'

export type Me = {
  userId: string
  tenantId: string
  displayName: string
  email: string
  role: Role
}

export type Service = {
  id: string
  key: string
  name: string
  description?: string
}

export type Incident = {
  id: string
  number: string
  title: string
  description?: string
  severity: string
  environment: string
  source: string
  status: string
  serviceId?: string
  serviceName?: string
  assigneeId?: string
  assigneeName?: string
  manualResolution: boolean
  resolvedAtUtc?: string
  createdAtUtc: string
  updatedAtUtc: string
  manualTransitions: string[]
}

export type IncidentList = {
  items: Incident[]
  page: number
  pageSize: number
  total: number
}

export type IncidentEvent = {
  id: string
  type: string
  actorId: string
  occurredAtUtc: string
  fieldName?: string
  fromValue?: string
  toValue?: string
}

export type DashboardServiceHealth = {
  serviceId: string | null
  serviceName: string | null
  openIncidents: number
  criticalOrHighOpen: number
}

export type DashboardActivity = {
  eventId: string
  incidentId: string
  incidentNumber: string
  incidentTitle: string
  type: string
  fieldName?: string | null
  fromValue?: string | null
  toValue?: string | null
  occurredAtUtc: string
}

export type DashboardTrendDay = {
  date: string
  critical: number
  high: number
  medium: number
  low: number
}

export type DashboardSummary = {
  openIncidents: number
  criticalOrHighOpen: number
  awaitingApproval: number
  resolvedLast7Days: number
  meanTimeToResolveMinutes: number | null
  services: DashboardServiceHealth[]
  recentActivity: DashboardActivity[]
  trend: DashboardTrendDay[]
  generatedAtUtc: string
}
