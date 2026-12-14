import { router, useLocalSearchParams } from 'expo-router';
import { useState } from 'react';
import { View } from 'react-native';
import { reviewBadge, SafetyRules, StepList, SuppliesCard } from '@/features/CarePlan';
import { DevicesTab } from '@/features/Devices';
import { NewRecording } from '@/features/Draft';
import { VisualQuestionReview } from '@/features/VisualQuestionReview';
import { pendingReview, questionRows } from '@/model/visualQuestions';
import { ComingSoon, PlanStatus, stepNames } from '@/features/status';
import { actionNeedsReview } from '@/model/plan';
import { usePlan } from '@/store/PlanStore';
import { Banner, Body, LinkText, Nav, Screen, Segmented, Tabs } from '@/ui/components';

// N2 Care Steps, N3 Safety Rules, and N5 (N2 with the "saved" banner, after Save & sync).
export default function NurseInstruction() {
  const { patientId, saved, tab: openTab, paired } = useLocalSearchParams<{ patientId: string; saved?: string; tab?: string; paired?: string }>();
  const { current, patient, demo } = usePlan();
  const [tab, setTab] = useState<'instruction' | 'feedback' | 'devices'>(openTab === 'devices' && !demo ? 'devices' : 'instruction');
  const [view, setView] = useState<'steps' | 'rules'>('steps');
  const [reviewingQuestions, setReviewingQuestions] = useState(false);

  if (!current || !patient) return <Screen><PlanStatus /></Screen>;
  const { plan } = current;
  const firstName = patient.name.split(' ')[0];
  const questions = questionRows(plan);
  const pending = questions.filter(({ target }) => pendingReview(target)).length;
  if (reviewingQuestions && questions.length)
    return <VisualQuestionReview key={current.version} plan={plan} close={() => setReviewingQuestions(false)} />;
  const changed = stepNames(plan, current.changed_step_ids);
  const firstOpen = saved
    ? current.changed_step_ids.slice(0, 1)
    : plan.steps.filter((s) => s.actions.some(actionNeedsReview)).slice(0, 1).map((s) => s.step_id);

  return (
    <Screen>
      <Nav title={patient.name} sub={[plan.procedure_title, patient.note].filter(Boolean).join(' · ')} back />
      <Tabs
        items={[
          { label: 'Instruction', active: tab === 'instruction', onPress: () => setTab('instruction') },
          { label: demo ? 'Home Care Feedback' : 'Feedback', active: tab === 'feedback', onPress: () => setTab('feedback') },
          ...(demo ? [] : [{ label: 'Devices', active: tab === 'devices', onPress: () => setTab('devices') }]),
        ]}
      />
      {tab === 'devices' ? (
        <DevicesTab justPaired={!!paired} />
      ) : tab === 'feedback' ? (
        <ComingSoon what="Home care feedback" />
      ) : (
        <Body>
          {!demo && <NewRecording />}
          <Segmented
            items={[
              { label: 'Care Steps', active: view === 'steps', onPress: () => setView('steps') },
              { label: 'Safety Rules', active: view === 'rules', onPress: () => setView('rules') },
            ]}
          />
          {questions.length > 0 && (
            <LinkText onPress={() => setReviewingQuestions(true)}>
              Questions & guidance · {pending ? `${pending} pending review` : 'Review wording'}
            </LinkText>
          )}
          {view === 'steps' ? (
            <View style={{ gap: 10 }}>
              {saved && (
                <Banner tone="green">
                  {`✓ Saved and synced to ${firstName}’s app and headset.`}
                  {changed ? ` ${firstName} will see “${changed} updated”.` : ''}
                </Banner>
              )}
              {!saved && (
                <SuppliesCard plan={plan} onEdit={() => router.push({ pathname: '/nurse/[patientId]/supplies', params: { patientId } })} />
              )}
              <StepList
                key={`${current.version}-${saved ?? ''}`}
                plan={plan}
                badgeFor={reviewBadge}
                initiallyOpen={firstOpen}
                onActionPress={(a) =>
                  router.push({ pathname: '/nurse/[patientId]/action/[actionId]', params: { patientId, actionId: a.action_id } })
                }
              />
            </View>
          ) : (
            <SafetyRules plan={plan} caption="Checked the whole time, in every home session" />
          )}
        </Body>
      )}
    </Screen>
  );
}
