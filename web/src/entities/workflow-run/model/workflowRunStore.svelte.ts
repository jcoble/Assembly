import { engineStreamStore } from '@/shared/api';
import { toWorkflowRunSummary, type WorkflowRunSummary } from './workflowRunSnapshot';

class WorkflowRunStore {
  get runs(): WorkflowRunSummary[] {
    return engineStreamStore
      .topicItems('runs')
      .filter((item) => item.key.kind === 'run')
      .map(toWorkflowRunSummary);
  }

  watchMachine(machine: string): () => void {
    return engineStreamStore.watchScope({ machine, topic: 'runs', key: null });
  }
}

export const workflowRunStore = new WorkflowRunStore();
