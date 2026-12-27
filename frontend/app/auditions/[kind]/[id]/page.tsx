import { describe, MeetingsPage, type MeetingsProps } from "@/components/meetings-page";

export const generateMetadata = (props: MeetingsProps) => describe(props, "auditions");

export default function Page(props: MeetingsProps) {
  return <MeetingsPage props={props} nature="auditions" />;
}
