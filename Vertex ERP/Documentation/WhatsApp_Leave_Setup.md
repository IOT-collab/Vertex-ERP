# WhatsApp leave applications

## Release checklist

1. In Meta WhatsApp Manager, create a static leave Flow for the WABA containing sender `919205553092`. Import `vertex_leave_flow.json` using the JSON editor. Validate in Meta, preview and publish. Meta's validator is authoritative. Use the screen `LEAVE` as the entry screen.
2. Create a message template with a Flow button linked to the published Flow. Suggested name `vertex_apply_leave`, body `Apply for leave using the button below.`, button `Apply Leave`. Submit for review. Sync templates in MSG91 after approval and enable click count if required by MSG91.
3. Confirm `vertex_power_and_automation` has approved Approve/Reject quick replies. Its named body variables are `var_1` reason, `var_2` dates, `var_3` leave type, `var_4` company and `var_5` employee. Confirm `vertex_leave_status` is approved with four numbered variables in the order shown below. Check the exact language and namespace in MSG91.
4. Configure the approved Flow template name, sender and namespace in the server's protected configuration. The Flow name must be the *message template* name, not the Flow ID. Keep sending disabled while setting up webhooks.
5. Back up PostgreSQL and apply the two migrations listed below using the approved production database process. Deploy the reviewed build, preserving server configuration and data. The deployment package excludes `appsettings*.json`, so set the `WhatsAppLeave__...` settings on the server.
6. Configure both MSG91 webhooks below with the same independent secret stored in `WhatsAppLeave__WebhookToken`. Do not paste secrets into chat or commit them.
7. Enable the three verification switches only after confirming the actual template and webhook payloads in a controlled test. Verify one application, manager/HR decisions, rejection reasons and employee status delivery before general rollout.

The approval template is already configured locally. The Flow template name, server settings, migrations, webhook setup and live end-to-end verification still require completion. Meta approval alone does not activate sending.

## What is implemented

An employee sends `Leave` to the company number. The ERP queues a published Flow template. The employee opens the form and submits it in WhatsApp. An authenticated MSG91 inbound webhook associates the sender with exactly one active employee's registered phone, validates the leave, and saves it in ERP. The assigned manager gets a template with Approve and Reject quick replies. After manager approval, linked HR users in the same company receive a notification. A manager rejection closes the WhatsApp-origin request after the manager supplies a reason. The employee receives pending and final status templates.

New ERP and WhatsApp applications use the India calendar date at submission. For leave starting today or tomorrow, the manager reviews first and HR reviews after manager approval. For leave starting at least two calendar days later, both can review independently. Both approvals are required. Either rejection closes the request with a reason. Existing requests retain their legacy routing. WhatsApp decisions also cover new ERP-origin requests. A Reject tap prompts the approver to reply with the supplied `REASON <code> <reason>` within 15 minutes. The rejection is recorded after the reason is received.

## Meta and MSG91 setup

1. In Meta WhatsApp Manager select the WABA for the company number connected to MSG91. Create a Flow and import `vertex_leave_flow.json`. Validate in Meta's builder, preview and publish. Static form submission uses the message webhook. No Flow data-exchange endpoint is configured.
2. Create and get approval for a template with a Flow button linked to the published Flow. Use body text such as `Apply for leave using the button below.` and button `Apply Leave`. Record its exact name and language.
3. Configure the manager/HR notification template with exactly five body variables in this order. The existing approved template may be reused only if its actual approved body matches.

   ```
   Leave approval request from {{4}}
   Hi,
   {{5}} has applied for {{3}}.
   Reason: {{1}}
   Leave dates: {{2}}
   Please review the request in Vertex ERP.
   ```

   Add two **Quick Reply** buttons, in order `Approve` and `Reject`. Submit the template for Meta approval. An existing URL-button template cannot be used for these replies. Check the MSG91 template Code view for the exact button component format. The sender currently uses `button_1` and `button_2` with `subtype: quick_reply`, `type: text` and values matching the labels. Confirm this with a test send before enabling production.
4. Create a status template with exactly four body variables in this order, then obtain approval.

   ```
   Hi {{1}},
   Your leave request is {{2}}.
   Type: {{3}}
   Dates: {{4}}
   Please check Vertex ERP for details.
   ```

5. In MSG91 WhatsApp, sync templates. Confirm the exact approved names, language, namespace and connected sender number for this WABA. Do not reuse another WABA's namespace.
6. In MSG91 Webhook (New), create WhatsApp **On Inbound Request Received**, POST, JSON. Callback URL is `https://<your-erp-host>/api/integrations/msg91/whatsapp/leave`. Include `customerNumber`, `integratedNumber`, `uuid`, `contentType`, `text`, and `messages`. Add header `X-Vertex-Leave-Webhook-Token` with an independent random secret of at least 32 characters. Verify whether your account also requires **On Flow Request Received** for completed responses. Inspect a real test payload to confirm `messages[].interactive.nfm_reply.response_json` is present. Adapt the parser to the actual payload if your account uses a different format.
7. Create a second webhook for **On Outbound Report Received** for the manager/HR approval template. POST JSON to `https://<your-erp-host>/api/integrations/msg91/whatsapp/leave/delivery` with the same authentication header. Include `direction`, `integratedNumber`, `templateName`, `requestId`, `uuid`, and `customerNumber`. The inbound webhook must also include `button` and `replyMsgId` for quick replies. Verify that the outbound request ID matches the send response and that the reply ID matches the outbound Meta UUID. Decisions are ignored without a matching message, recipient and active approver. Configure a separate delivery webhook for this template so the existing task webhook remains unchanged.

## ERP configuration

Apply migrations `20261221000100_AddWhatsAppLeaveEvents` and `20261221000200_AddLeaveApprovalPolicy` before deploying the app. Production does not migrate at startup. Review and back up the database before applying migrations. The second migration adds approval-policy and HR-decision columns, keeping existing requests on Legacy.

## Reporting manager setup

Use HR Employee Management to edit each employee's Reporting Manager. Match the employee code before saving. The proposed department and leadership mappings are in `scripts/department-reporting-managers.csv` and `scripts/manager-reporting-hierarchy.csv`. These are reference files and are not imported automatically. Confirm the exact department names, company and employee codes in ERP, especially the two Rajkumar accounts. Assign leaders to their own reporting manager using the hierarchy file before assigning department members. Verify active manager logins and registered WhatsApp numbers. HR must have an active HR login linked to an employee in the same company with a registered number.

Set these settings securely in the deployment environment. Leave disabled until the templates, number and webhook are verified.

```json
{
  "WhatsAppLeave": {
    "Enabled": false,
    "TemplatesVerified": false,
    "ApprovalButtonsVerified": false,
    "FlowTemplateName": "<approved_flow_template>",
    "ManagerTemplateName": "<approved_manager_template>",
    "StatusTemplateName": "<approved_status_template>",
    "LanguageCode": "en",
    "Namespace": "<namespace_for_this_waba>",
    "CompanyName": "Vertex Power and Automation"
  }
}
```

Set `WhatsAppLeave__WebhookToken` through protected environment configuration and use the same value in MSG91. Set `WhatsAppLeave__SenderNumber` to the company sender. This leave-specific setting preserves the existing task sender. Production obtains the MSG91 authkey from the existing `Msg91-AuthKey` Key Vault secret. Do not commit credentials. The leave worker is controlled independently from the existing task notification sending switch.

For a controlled test environment, set `WhatsAppLeave__TemplatesVerified=true`, `WhatsAppLeave__ApprovalButtonsVerified=true` and `WhatsAppLeave__Enabled=true` after checking the template configuration. Restart the app and send one test from an authorized employee's WhatsApp. Check the employee's unique active phone, reporting manager with active login, HR employee/company links, and leave balance. The form requires matching dates and a session for half days, or matching dates and times within two hours for short leave. Verify both Approve and Reject paths, message correlation, duplicate callbacks and wrong-recipient rejection before enabling production.

## Verification

Check the saved application in ERP, the manager's notification, manager approval, HR notification and employee status. Inspect `WhatsAppLeaveEvents` for Pending, Accepted, Failed, Skipped or NeedsReview. Accepted means provider acceptance, not delivery. Check MSG91 logs for delivery. An uncertain send is held for review rather than automatically repeated. Failed validation does not create a leave request. The employee receives a generic correction message within the WhatsApp session.

MSG91 reference: https://msg91.com/help/whatsapp/whatsapp-flows-via-msg91

Webhook reference: https://msg91.com/help/webhook-new/how-to-receive-whatsapp-delivery-reports-via-webhook-new/
