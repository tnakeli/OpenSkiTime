"""GitHub labels. They mirror the local state for people; they never authorize anything."""

STATE_LABELS = {
    "triage": ["needs-triage"],
    "proposed": ["needs-approval"],
    "needs_info": ["needs-info"],
    "declined": ["needs-human"],
    "approved": ["agent:ready"],
    "developing": ["agent:working"],
    "verifying": ["agent:working"],
    "publishing": ["agent:working"],
    "reviewing": ["agent:review"],
    "checking": ["agent:review"],
    "awaiting_ci": ["agent:review"],
    "ready": ["needs-human"],
    "blocked": ["agent:blocked", "needs-human"],
    "cancelled": ["agent:blocked"],
    "merged": [],
}
FACTORY_LABELS = {
    "needs-triage": ("fbca04", "Waiting for factory triage"),
    "needs-info": ("d4c5f9", "More information is needed from the reporter"),
    "needs-approval": ("0e8a16", "A proposed work order waits for maintainer approval"),
    "agent:ready": ("1d76db", "Approved work order queued for an agent"),
    "agent:working": ("5319e7", "An agent is implementing this"),
    "agent:review": ("006b75", "Independent review or CI in progress"),
    "agent:blocked": ("b60205", "Factory work stopped; see the latest comment"),
    "agent:ignore": ("cccccc", "The factory never processes this issue"),
    "needs-human": ("e99695", "A maintainer decision or action is needed now"),
    "priority:P0": ("b60205", "Critical"),
    "priority:P1": ("d93f0b", "High"),
    "priority:P2": ("fbca04", "Medium"),
    "priority:P3": ("c2e0c6", "Low"),
}
MANAGED_LABELS = {label for labels in STATE_LABELS.values() for label in labels}
