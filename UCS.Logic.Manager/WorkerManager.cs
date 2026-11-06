using System.Collections.Generic;

namespace UCS.Logic.Manager;

internal class WorkerManager
{
	private readonly List<GameObject> m_vGameObjectReferences;

	internal int m_vWorkerCount;

	public WorkerManager()
	{
		m_vGameObjectReferences = new List<GameObject>();
		m_vWorkerCount = 0;
	}

	public static int GetFinishTaskOfOneWorkerCost()
	{
		return 0;
	}

	public static void RemoveGameObjectReferences(GameObject go)
	{
	}

	public void AllocateWorker(GameObject go)
	{
		if (m_vGameObjectReferences.IndexOf(go) == -1)
		{
			m_vGameObjectReferences.Add(go);
		}
	}

	public void DeallocateWorker(GameObject go)
	{
		if (m_vGameObjectReferences.IndexOf(go) != -1)
		{
			m_vGameObjectReferences.Remove(go);
		}
	}

	public void DecreaseWorkerCount()
	{
		m_vWorkerCount--;
	}

	public void FinishTaskOfOneWorker()
	{
		GameObject shortestTaskGO = GetShortestTaskGO();
		if (shortestTaskGO != null && shortestTaskGO.ClassId != 3)
		{
			ConstructionItem constructionItem = (ConstructionItem)shortestTaskGO;
			if (constructionItem.IsConstructing())
			{
				constructionItem.SpeedUpConstruction();
			}
		}
	}

	public int GetFreeWorkers()
	{
		return m_vWorkerCount - m_vGameObjectReferences.Count;
	}

	public GameObject GetShortestTaskGO()
	{
		GameObject shortestTaskGO = null;
		int shortestGOTime = 0;
		// A player's short builder list does not justify ThreadPool partitioning.
		// The old Parallel.ForEach also raced on all three selection variables.
		foreach (GameObject go in m_vGameObjectReferences)
		{
			int currentGOTime = -1;
			if (go.ClassId != 3)
			{
				ConstructionItem constructionItem = (ConstructionItem)go;
				if (constructionItem.IsConstructing())
				{
					currentGOTime = constructionItem.GetRemainingConstructionTime();
				}
			}
			if (shortestTaskGO == null)
			{
				if (currentGOTime > -1)
				{
					shortestTaskGO = go;
					shortestGOTime = currentGOTime;
				}
			}
			else if (currentGOTime > -1 && currentGOTime < shortestGOTime)
			{
				shortestGOTime = currentGOTime;
				shortestTaskGO = go;
			}
		}
		return shortestTaskGO;
	}

	public void IncreaseWorkerCount()
	{
		m_vWorkerCount++;
	}
}
