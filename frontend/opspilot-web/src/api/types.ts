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
