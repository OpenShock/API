import {
  CodeDisplay,
  CtaButton,
  Greeting,
  Layout,
  Paragraph,
  RawLinkFallback,
  SecurityNotice,
  Signoff,
} from './_lib/components.tsx';

export interface EmailVerificationProps {
  'To.Name': string;
  VerifyCode: string;
  VerifyLink: string;
}

export const subject = 'Verify your new OpenShock email address';

export const sampleProps: EmailVerificationProps = {
  'To.Name': 'shockee',
  VerifyCode: 'ABCD-1234',
  VerifyLink: 'https://openshock.app/verify-email#id=preview&code=ABCD-1234',
};

export function EmailVerification(props: EmailVerificationProps) {
  return (
    <Layout
      heading="Verify your email"
      preview="Confirm this email address to apply the change on your OpenShock account."
    >
      <Greeting name={props['To.Name']} />
      <Paragraph>
        Please confirm this is your email address by entering this code where
        you asked for the change. The change will only take effect once this
        address has been verified.
      </Paragraph>
      <CodeDisplay>{props.VerifyCode}</CodeDisplay>
      <Paragraph>
        Reading this in the browser where you asked for the change? The button
        confirms it straight away. Anywhere else you can sign in to confirm it
        there instead.
      </Paragraph>
      <CtaButton href={props.VerifyLink}>Verify email</CtaButton>
      <RawLinkFallback href={props.VerifyLink} />
      <SecurityNotice>
        If you did not request this change, you can safely ignore this email.
        Your account email will not be updated.
      </SecurityNotice>
      <Signoff />
    </Layout>
  );
}

export default function Preview_EmailVerification() {
  return <EmailVerification {...sampleProps} />;
}
