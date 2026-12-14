import { Redirect, Stack, useLocalSearchParams } from 'expo-router';
import { DEMO_PATIENT_ID } from '@/data/demo';
import { PlanProvider } from '@/store/PlanStore';
import { useSession } from '@/store/Session';
import { color } from '@/ui/theme';

// Everything about one patient. The demo needs no sign-in; every other patient does.
export default function PatientLayout() {
  const { patientId } = useLocalSearchParams<{ patientId: string }>();
  const { session } = useSession();
  if (patientId !== DEMO_PATIENT_ID && session?.kind !== 'nurse') return <Redirect href="/" />;
  return (
    <PlanProvider patientId={patientId}>
      <Stack screenOptions={{ headerShown: false, contentStyle: { backgroundColor: color.bg } }} />
    </PlanProvider>
  );
}
