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

export interface PasswordResetProps {
  'To.Name': string;
  ResetCode: string;
  ResetLink: string;
}

export const subject = 'Reset your OpenShock password';

export const sampleProps: PasswordResetProps = {
  'To.Name': 'shockee',
  ResetCode: 'ABCD-1234',
  ResetLink: 'https://openshock.app/reset-password#id=preview&code=ABCD-1234',
};

export function PasswordReset(props: PasswordResetProps) {
  return (
    <Layout
      heading="Password reset"
      preview="Your code to reset the password for your OpenShock account."
    >
      <Greeting name={props['To.Name']} />
      <Paragraph>
        We received a request to reset the password for your OpenShock account.
        Enter this code in the browser where you asked for the reset to choose a
        new one.
      </Paragraph>
      <CodeDisplay>{props.ResetCode}</CodeDisplay>
      <Paragraph>
        Reading this in that same browser? The button takes you straight to
        choosing a new password. On any other device it shows the code, and
        lets you reset your password there instead.
      </Paragraph>
      <CtaButton href={props.ResetLink}>Reset password</CtaButton>
      <RawLinkFallback href={props.ResetLink} />
      <SecurityNotice>
        The code is single-use and expires in one hour. If you did not request a
        password reset, you can safely ignore this email. Your password will
        remain unchanged. If you receive these messages repeatedly, sign in and
        review your account's recent activity.
      </SecurityNotice>
      <Signoff />
    </Layout>
  );
}

export default function Preview_PasswordReset() {
  return <PasswordReset {...sampleProps} />;
}
