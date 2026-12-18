# Samwise.Inputs.Email

This is the complete application module for email input. It owns email account and polling configuration documents, received- and sent-email event documents, source snapshots, reader and authorization ports, processing and configuration use cases, specifications, locking, and initialization.

Protocol adapters remain separate: `Samwise.Infrastructure.Email.Imap` implements mailbox access and polling, while `Samwise.Infrastructure.Email.Microsoft365` implements Microsoft authorization. Both depend on this module. The module hands captured events to the generic intake pipeline in `Samwise.Logic`; generic application code does not depend on email types.

Each captured email snapshots the configured mailbox name and address. Its computed Intake text states whether the message was received by or sent by `You`, and sent-message context uses the same perspective. This prevents the agent from treating the owner's own reply or promise as a new request from the other participant.

Received and sent events also expose captured source metadata through the generic inbound-event contract. Automatic approval receives mailbox/UID identity, Message-ID and the explicit attachment inventory separately from its abbreviated text. These are stored source facts, not authorization or provider MCP account/message IDs; Planning must resolve those through the integration's own tools.
